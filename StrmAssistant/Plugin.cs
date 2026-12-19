using Emby.Media.Common.Extensions;
using Emby.Web.GenericEdit.Common;
using Emby.Web.GenericEdit.Elements;
using Emby.Web.GenericEdit.Elements.List;
using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Notifications;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Events;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;
using StrmAssistant.Common;
using StrmAssistant.IntroSkip;
using StrmAssistant.Mod;
using StrmAssistant.Options;
using StrmAssistant.Properties;
using StrmAssistant.ScheduledTask;
using StrmAssistant.Web.Helper;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using static StrmAssistant.Options.GeneralOptions;
using static StrmAssistant.Options.IntroSkipOptions;
using static StrmAssistant.Options.MediaInfoExtractOptions;
using static StrmAssistant.Options.MetadataEnhanceOptions;
using static StrmAssistant.Options.Utility;

namespace StrmAssistant
{
    public class Plugin: BasePluginSimpleUI<PluginOptions>, IHasThumbImage
    {
        public static Plugin Instance { get; private set; }
        public static LibraryApi LibraryApi { get; private set; }
        public static MediaInfoApi MediaInfoApi { get; private set; }
        public static ChapterApi ChapterApi { get; private set; }
        public static FingerprintApi FingerprintApi { get; private set; }
        public static NotificationApi NotificationApi { get; private set; }
        public static SubtitleApi SubtitleApi { get; private set; }
        public static PlaySessionMonitor PlaySessionMonitor { get; private set; }
        public static MetadataApi MetadataApi { get; private set; }
        public static VideoThumbnailApi VideoThumbnailApi { get; private set; }

        private readonly Guid _id = new Guid("63c322b7-a371-41a3-b11f-04f8418b37d8");

        public readonly ILogger Logger;
        public readonly IApplicationHost ApplicationHost;
        public readonly IApplicationPaths ApplicationPaths;

        private readonly ILibraryManager _libraryManager;
        private readonly IUserManager _userManager;
        private readonly IUserDataManager _userDataManager;
        private readonly IProviderManager _providerManager;
        private readonly IFileSystem _fileSystem;
        private readonly ITaskManager _taskManager;

        private bool _currentSuppressOnOptionsSaved;
        private int _currentMaxConcurrentCount;
        private int _currentTier2ConcurrentCount;
        private bool _currentPersistMediaInfo;
        private bool _currentMediaInfoRestoreMode;
        private bool _currentCatchupMode;
        private bool _currentEnableIntroSkip;
        private bool _currentUnlockIntroSkip;
        private bool _currentMergeMultiVersion;
        private bool _currentEnhanceChineseSearch;

        private static readonly HashSet<string> ExcludedCollectionTypes = new HashSet<string>
        {
            CollectionType.Books.ToString(),
            CollectionType.Photos.ToString(),
            CollectionType.Games.ToString(),
            CollectionType.LiveTv.ToString(),
            CollectionType.Playlists.ToString(),
            CollectionType.BoxSets.ToString()
        };

        public Plugin(IApplicationHost applicationHost, IApplicationPaths applicationPaths, ILogManager logManager,
            IFileSystem fileSystem, ILibraryManager libraryManager, ISessionManager sessionManager,
            IItemRepository itemRepository, INotificationManager notificationManager, ILibraryMonitor libraryMonitor,
            IMediaSourceManager mediaSourceManager, IMediaMountManager mediaMountManager,
            IProviderManager providerManager, IMediaProbeManager mediaProbeManager,
            ILocalizationManager localizationManager, IUserManager userManager, IUserDataManager userDataManager,
            IFfmpegManager ffmpegManager, IMediaEncoder mediaEncoder, IJsonSerializer jsonSerializer,
            IHttpClient httpClient, IServerApplicationHost serverApplicationHost,
            IServerConfigurationManager configurationManager, ITaskManager taskManager,
            IImageExtractionManager imageExtractionManager, IServerApplicationPaths serverApplicationPaths) : base(applicationHost)
        {
            Instance = this;
            Logger = logManager.GetLogger(Name);
            Logger.Info("Plugin is getting loaded.");

            // 旧配置兼容迁移必须在第一次 GetOptions() 之前完成：
            // 否则旧版 ModOptions 节里的搜索开关读不到新节 SearchEnhanceOptions，会静默变成关闭。
            MigrateLegacyOptionsFile(applicationPaths);

            // 本分支按 Emby 4.9 的公开接口编译（IItemRepository / IMediaSourceManager / IMediaMountManager 均有变更），
            // 在 4.8 及更早版本上会因找不到方法而报 MissingMethodException，这里提前给出明确提示。
            if (applicationHost?.ApplicationVersion is { } appVersion && appVersion < new Version("4.9.0.0"))
            {
                Logger.Warn(
                    $"This build requires Emby Server 4.9.0.0 or later, current version is {appVersion}. " +
                    "Please upgrade Emby or use the official 2.0.0.x build for Emby 4.8.");
            }

            ApplicationHost = applicationHost;
            ApplicationPaths = applicationPaths;

            _libraryManager = libraryManager;
            _userManager = userManager;
            _userDataManager = userDataManager;
            _providerManager = providerManager;
            _fileSystem = fileSystem;
            _taskManager = taskManager;

            _currentMaxConcurrentCount = GetOptions().GeneralOptions.MaxConcurrentCount;
            _currentPersistMediaInfo = GetOptions().MediaInfoExtractOptions.PersistMediaInfoMode !=
                                       PersistMediaInfoOption.None.ToString();
            _currentMediaInfoRestoreMode = GetOptions().MediaInfoExtractOptions.PersistMediaInfoMode ==
                                           PersistMediaInfoOption.Restore.ToString();
            _currentCatchupMode = GetOptions().GeneralOptions.CatchupMode;
            _currentEnableIntroSkip = GetOptions().IntroSkipOptions.EnableIntroSkip;
            _currentUnlockIntroSkip = GetOptions().IntroSkipOptions.UnlockIntroSkip;
            _currentMergeMultiVersion = GetOptions().ExperienceEnhanceOptions.MergeMultiVersion;
            _currentEnhanceChineseSearch = GetOptions().SearchEnhanceOptions.EnhanceChineseSearch;
            InitializeOptionCache();

            Logger.Info("Third-party plugins detected: " + ThirdPartyPluginApi.DescribeLoadedPlugins());

            var resetDebugMode = false;
            if (GetOptions().AboutOptions.DebugMode)
            {
                DebugMode = true;
                GetOptions().AboutOptions.DebugMode = false;
                // 延迟到各 API 与补丁模块实例化完成之后再落盘，避免 OnOptionsSaved 在构造期访问尚未初始化的 LibraryApi 等成员
                resetDebugMode = true;
            }
            else if (Debugger.IsAttached)
            {
                DebugMode = true;
            }

            LibraryApi = new LibraryApi(libraryManager, providerManager, fileSystem, mediaMountManager, userManager);
            MediaInfoApi = new MediaInfoApi(libraryManager, fileSystem, providerManager, mediaSourceManager,
                itemRepository, jsonSerializer, libraryMonitor);
            ChapterApi = new ChapterApi(libraryManager, itemRepository);
            FingerprintApi = new FingerprintApi(libraryManager, fileSystem, applicationPaths, ffmpegManager,
                mediaEncoder, mediaMountManager, jsonSerializer, itemRepository, serverApplicationHost);
            PlaySessionMonitor = new PlaySessionMonitor(libraryManager, userManager, sessionManager);
            NotificationApi = new NotificationApi(notificationManager, userManager, sessionManager);
            SubtitleApi = new SubtitleApi(libraryManager, fileSystem, mediaProbeManager, localizationManager,
                itemRepository);
            MetadataApi = new MetadataApi(libraryManager, fileSystem, configurationManager, localizationManager,
                jsonSerializer, httpClient);
            VideoThumbnailApi = new VideoThumbnailApi(libraryManager, fileSystem, imageExtractionManager, itemRepository,
                mediaMountManager, serverApplicationPaths, libraryMonitor, ffmpegManager);
            ShortcutMenuHelper.Initialize(configurationManager);

            // 移植自完整社区版的 Harmony 补丁框架，当前只挂「代理服务器」
            PatchManager.InitializeMods();
            PatchManager.Initialize();

            if (_currentCatchupMode) QueueManager.Initialize();
            if (_currentEnableIntroSkip) PlaySessionMonitor.Initialize();

            _libraryManager.ItemAdded += OnItemAdded;
            _libraryManager.ItemRemoved += OnItemRemoved;
            _providerManager.RefreshCompleted += OnRefreshCompleted;
            _userManager.UserCreated += OnUserCreated;
            _userManager.UserDeleted += OnUserDeleted;
            _userManager.UserConfigurationUpdated += OnUserConfigurationUpdated;
            _userDataManager.UserDataSaved += OnUserDataSaved;
            CollectionFolder.LibraryOptionsUpdated += OnLibraryOptionsUpdated;

            if (resetDebugMode)
            {
                SavePluginOptionsSuppress();
            }
        }

        private void OnRefreshCompleted(object sender, GenericEventArgs<RefreshProgressInfo> e)
        {
            if (_libraryManager.IsScanRunning) return;

            if (_currentMergeMultiVersion && e.Argument.Item.IsTopParent)
            {
                var library = e.Argument.CollectionFolders.OfType<CollectionFolder>().FirstOrDefault();

                if (library != null && (library.CollectionType == CollectionType.Movies.ToString() ||
                                        library.CollectionType is null))
                {
                    MergeMultiVersionTask.CurrentScanLibrary.Value = library;

                    var mergeMoviesTask = _taskManager.ScheduledTasks.FirstOrDefault(t =>
                        t.ScheduledTask is MergeMultiVersionTask);

                    if (mergeMoviesTask != null)
                    {
                        _ = _taskManager.Execute(mergeMoviesTask, new TaskOptions());
                    }
                }
            }
        }

        private void OnUserCreated(object sender, GenericEventArgs<User> e)
        {
            LibraryApi.FetchUsers();
        }

        private void OnUserDeleted(object sender, GenericEventArgs<User> e)
        {
            LibraryApi.FetchUsers();
        }
        
        private void OnUserConfigurationUpdated(object sender, GenericEventArgs<User> e)
        {
            if (e.Argument.Policy.IsAdministrator) LibraryApi.FetchAdminOrderedViews();
        }

        private void OnLibraryOptionsUpdated(object sender, GenericEventArgs<Tuple<CollectionFolder, LibraryOptions>> e)
        {
            var library = e.Argument.Item1;

            if (!LibraryApi.ExcludedCollectionTypes.Contains(library.CollectionType))
            {
                LibraryApi.UpdateLibraryPathsInScope();

                if (library.CollectionType == CollectionType.TvShows.ToString() || library.CollectionType is null)
                {
                    PlaySessionMonitor.UpdateLibraryPathsInScope();
                    FingerprintApi.UpdateLibraryPathsInScope();

                    if (_currentUnlockIntroSkip)
                        FingerprintApi.UpdateLibraryIntroDetectionFingerprintLength();

                    if (_currentMergeMultiVersion)
                        LibraryApi.EnsureLibraryEnabledAutomaticSeriesGrouping();
                }
            }
        }

        private async void OnItemAdded(object sender, ItemChangeEventArgs e)
        {
            try
            {
                var deserializeResult = false;

                if (_currentPersistMediaInfo && e.Item is Video)
                {
                    deserializeResult = LibraryApi.HasMediaInfo(e.Item);

                    var directoryService = new DirectoryService(Logger, _fileSystem);

                    if (!deserializeResult)
                    {
                        deserializeResult = await MediaInfoApi.DeserializeMediaInfo(e.Item, directoryService,
                            "OnItemAdded Restore", true).ConfigureAwait(false);
                    }
                    else
                    {
                        _ = MediaInfoApi.SerializeMediaInfo(e.Item.InternalId, directoryService, true,
                            "OnItemAdded Overwrite").ConfigureAwait(false);
                    }
                }

                if (_currentCatchupMode && (e.Item is Video || e.Item is Audio))
                {
                    if (_currentUnlockIntroSkip && IsCatchupTaskSelected(CatchupTask.Fingerprint) &&
                        e.Item is Episode && FingerprintApi.IsLibraryInScope(e.Item) &&
                        (!deserializeResult || FingerprintApi.IsExtractNeeded(e.Item)))
                    {
                        QueueManager.FingerprintItemQueue.Enqueue(e.Item);
                    }
                    else
                    {
                        if (IsCatchupTaskSelected(CatchupTask.MediaInfo) && !deserializeResult)
                        {
                            QueueManager.MediaInfoExtractItemQueue.Enqueue(e.Item);
                        }

                        if (IsCatchupTaskSelected(CatchupTask.IntroSkip) &&
                            e.Item is Episode && PlaySessionMonitor.IsLibraryInScope(e.Item))
                        {
                            if (!deserializeResult)
                            {
                                QueueManager.MediaInfoExtractItemQueue.Enqueue(e.Item);
                            }
                            else if (e.Item is Episode episode && ChapterApi.SeasonHasIntroCredits(episode))
                            {
                                QueueManager.IntroSkipItemQueue.Enqueue(episode);
                            }
                        }
                    }

                    if (IsCatchupTaskSelected(CatchupTask.EpisodeRefresh) && e.Item is Episode ep &&
                        LibraryApi.IsPremiereDateInScope(ep, DateTimeOffset.UtcNow.AddDays(-90), false))
                    {
                        QueueManager.EpisodeRefreshItemQueue.Enqueue(ep);
                    }
                }

                if (e.Item is Movie || e.Item is Series || e.Item is Episode)
                {
                    NotificationApi.FavoritesUpdateSendNotification(e.Item);
                }
            }
            catch (Exception ex)
            {
                Logger.Debug(ex.Message);
                Logger.Debug(ex.StackTrace);
            }
        }

        private void OnItemRemoved(object sender, ItemChangeEventArgs e)
        {
            if (!_currentMediaInfoRestoreMode && e.Item is Video)
            {
                var directoryService = new DirectoryService(Logger, _fileSystem);
                MediaInfoApi.DeleteMediaInfoJson(e.Item, directoryService, "Item Removed Event");
            }
        }

        private void OnUserDataSaved(object sender, UserDataSaveEventArgs e)
        {
            if (e.UserData.IsFavorite)
            {
                if (_currentUnlockIntroSkip && _currentCatchupMode && IsCatchupTaskSelected(CatchupTask.Fingerprint) &&
                    FingerprintApi.IsLibraryInScope(e.Item) && (e.Item is Episode || e.Item is Series))
                {
                    QueueManager.FingerprintItemQueue.Enqueue(e.Item);
                }
                else if (_currentCatchupMode && IsCatchupTaskSelected(CatchupTask.MediaInfo))
                {
                    QueueManager.MediaInfoExtractItemQueue.Enqueue(e.Item);
                }
            }
        }

        public ImageFormat ThumbImageFormat => ImageFormat.Png;

        public override string Description => "提取媒体信息并启用片头片尾跳过";

        public override Guid Id => _id;

        public sealed override string Name => "Strm Assistant";

        public string CurrentVersion => Assembly.GetExecutingAssembly().GetName().Version?.ToString();

        public string UserAgent => $"{Name}/{CurrentVersion}";

        public CultureInfo DefaultUICulture => new CultureInfo("zh-CN");

        public bool DebugMode;

        public bool IsModSupported => false;

        public Stream GetThumbImage()
        {
            var type = GetType();
            return type.Assembly.GetManifestResourceStream(type.Namespace + ".Properties.thumb.png");
        }

        public PluginOptions GetPluginOptions()
        {
            return GetOptions();
        }

        public void SavePluginOptionsSuppress()
        {
            var options = GetOptions();
            if (options is null) return;

            _currentSuppressOnOptionsSaved = true;
            try
            {
                SaveOptions(options);
            }
            finally
            {
                _currentSuppressOnOptionsSaved = false;
            }
        }

        private static string FilterScopeByList(string scope, IEnumerable<EditorSelectOption> list)
        {
            // 启动阶段尚未打开设置页（OnBeforeShowUI 未填充选项列表）时 list 为 null，
            // 必须原样保留已保存的 scope，既不能抛空引用，也不能把它误清空。
            if (list is null) return scope;

            var validValues = new HashSet<string>(list.Select(option => option.Value));

            return string.Join(",",
                scope?.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Where(validValues.Contains) ??
                Enumerable.Empty<string>());
        }

        protected override bool OnOptionsSaving(PluginOptions options)
        {
            if (options is null) return base.OnOptionsSaving(null);

            if (options.GeneralOptions != null)
            {
                if (string.IsNullOrEmpty(options.GeneralOptions.CatchupTaskScope))
                {
                    options.GeneralOptions.CatchupTaskScope = CatchupTask.MediaInfo.ToString();
                }
                else if (options.IntroSkipOptions?.UnlockIntroSkip == false)
                {
                    var taskScope = options.GeneralOptions.CatchupTaskScope;
                    var selectedTasks = taskScope.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                        .Where(f => f != CatchupTask.Fingerprint.ToString())
                        .ToList();
                    options.GeneralOptions.CatchupTaskScope = string.Join(",", selectedTasks);
                }
            }

            if (options.MediaInfoExtractOptions != null)
            {
                options.MediaInfoExtractOptions.LibraryScope = FilterScopeByList(
                    options.MediaInfoExtractOptions.LibraryScope,
                    options.MediaInfoExtractOptions.LibraryList);
            }

            if (options.IntroSkipOptions != null)
            {
                options.IntroSkipOptions.LibraryScope = FilterScopeByList(
                    options.IntroSkipOptions.LibraryScope,
                    options.IntroSkipOptions.LibraryList);

                options.IntroSkipOptions.UserScope = FilterScopeByList(
                    options.IntroSkipOptions.UserScope,
                    options.IntroSkipOptions.UserList);

                if (options.IntroSkipOptions.MarkerEnabledLibraryList != null)
                {
                    options.IntroSkipOptions.MarkerEnabledLibraryScope =
                        options.IntroSkipOptions.MarkerEnabledLibraryScope
                            ?.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                            .Contains("-1") == true
                            ? "-1"
                            : FilterScopeByList(options.IntroSkipOptions.MarkerEnabledLibraryScope,
                                options.IntroSkipOptions.MarkerEnabledLibraryList);
                }
            }

            return base.OnOptionsSaving(options);
        }

        protected override void OnOptionsSaved(PluginOptions options)
        {
            if (options is null)
            {
                base.OnOptionsSaved(null);
                return;
            }

            var suppress = _currentSuppressOnOptionsSaved;
            var generalOptions = options.GeneralOptions;
            var mediaInfoOptions = options.MediaInfoExtractOptions;
            var introSkipOptions = options.IntroSkipOptions;
            var experienceOptions = options.ExperienceEnhanceOptions;

            if (generalOptions != null)
            {
                if (_currentCatchupMode != generalOptions.CatchupMode)
                {
                    _currentCatchupMode = generalOptions.CatchupMode;
                    if (generalOptions.CatchupMode)
                    {
                        QueueManager.Initialize();
                    }
                    else
                    {
                        QueueManager.Dispose();
                    }
                }
                UpdateCatchupScope();

                if (!suppress)
                {
                    Logger.Info("CatchupMode is set to {0}", generalOptions.CatchupMode);
                    var catchupTaskScope = GetSelectedCatchupTaskDescription();
                    Logger.Info("CatchupTaskScope is set to {0}",
                        string.IsNullOrEmpty(catchupTaskScope) ? "EMPTY" : catchupTaskScope);
                }

                if (!suppress)
                {
                    Logger.Info("IncludeExtra is set to {0}", mediaInfoOptions?.IncludeExtra == true);
                    Logger.Info("MaxConcurrentCount is set to {0}", generalOptions.MaxConcurrentCount);
                    Logger.Info("CooldownDurationSeconds is set to {0}", generalOptions.CooldownDurationSeconds);
                    Logger.Info("Tier2 MaxConcurrentCount is set to {0}", generalOptions.Tier2MaxConcurrentCount);

                    var libraryScope = string.Join(", ",
                        mediaInfoOptions?.LibraryScope
                            ?.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(v =>
                                mediaInfoOptions.LibraryList?.FirstOrDefault(option => option.Value == v)?.Name) ??
                        Enumerable.Empty<string>());
                    Logger.Info("MediaInfoExtract - LibraryScope is set to {0}",
                        string.IsNullOrEmpty(libraryScope) ? "ALL" : libraryScope);
                }
                if (_currentMaxConcurrentCount != generalOptions.MaxConcurrentCount)
                {
                    _currentMaxConcurrentCount = generalOptions.MaxConcurrentCount;

                    QueueManager.UpdateMasterSemaphore(_currentMaxConcurrentCount);

                    FingerprintApi?.PatchTimeout(_currentMaxConcurrentCount);
                }
                if (_currentTier2ConcurrentCount != generalOptions.Tier2MaxConcurrentCount)
                {
                    _currentTier2ConcurrentCount = generalOptions.Tier2MaxConcurrentCount;

                    QueueManager.UpdateTier2Semaphore(_currentTier2ConcurrentCount);
                }
            }
            LibraryApi?.UpdateLibraryPathsInScope();

            if (mediaInfoOptions != null)
            {
                if (!suppress)
                {
                    Logger.Info("PersistMediaInfoMode is set to {0}", mediaInfoOptions.PersistMediaInfoMode);
                    Logger.Info("MediaInfoJsonRootFolder is set to {0}",
                        !string.IsNullOrEmpty(mediaInfoOptions.MediaInfoJsonRootFolder)
                            ? mediaInfoOptions.MediaInfoJsonRootFolder
                            : "EMPTY");
                }

                _currentPersistMediaInfo = mediaInfoOptions.PersistMediaInfoMode !=
                                           PersistMediaInfoOption.None.ToString();
                _currentMediaInfoRestoreMode = mediaInfoOptions.PersistMediaInfoMode ==
                                               PersistMediaInfoOption.Restore.ToString();
            }

            if (introSkipOptions != null)
            {
                if (!suppress)
                {
                    Logger.Info("EnableIntroSkip is set to {0}", introSkipOptions.EnableIntroSkip);
                    Logger.Info("MaxIntroDurationSeconds is set to {0}", introSkipOptions.MaxIntroDurationSeconds);
                    Logger.Info("MaxCreditsDurationSeconds is set to {0}", introSkipOptions.MaxCreditsDurationSeconds);
                    Logger.Info("MinOpeningPlotDurationSeconds is set to {0}",
                        introSkipOptions.MinOpeningPlotDurationSeconds);
                }
                if (_currentEnableIntroSkip != introSkipOptions.EnableIntroSkip)
                {
                    _currentEnableIntroSkip = introSkipOptions.EnableIntroSkip;
                    if (introSkipOptions.EnableIntroSkip)
                    {
                        PlaySessionMonitor?.Initialize();
                    }
                    else
                    {
                        PlaySessionMonitor?.Dispose();
                    }
                }

                UpdateIntroSkipPreferences();

                if (!suppress)
                {
                    var intoSkipLibraryScope = string.Join(", ",
                        introSkipOptions.LibraryScope?.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(v => introSkipOptions.LibraryList?
                                .FirstOrDefault(option => option.Value == v)
                                ?.Name) ?? Enumerable.Empty<string>());
                    Logger.Info("IntroSkip - LibraryScope is set to {0}",
                        string.IsNullOrEmpty(intoSkipLibraryScope) ? "ALL" : intoSkipLibraryScope);

                    var introSkipUserScope = string.Join(", ",
                        introSkipOptions.UserScope?.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(v => introSkipOptions.UserList?
                                .FirstOrDefault(option => option.Value == v)
                                ?.Name) ?? Enumerable.Empty<string>());
                    Logger.Info("IntroSkip - UserScope is set to {0}",
                        string.IsNullOrEmpty(introSkipUserScope) ? "ALL" : introSkipUserScope);

                    Logger.Info("IntroSkip - ClientScope is set to {0}", introSkipOptions.ClientScope);
                    var introSkipPreferences = GetSelectedIntroSkipPreferenceDescription();

                    Logger.Info("IntroSkipPreferences is set to {0}",
                        string.IsNullOrEmpty(introSkipPreferences) ? "EMPTY" : introSkipPreferences);
                }
            }
            PlaySessionMonitor?.UpdateLibraryPathsInScope();
            PlaySessionMonitor?.UpdateUsersInScope();
            PlaySessionMonitor?.UpdateClientInScope();

            if (introSkipOptions != null)
            {
                if (!suppress)
                {
                    Logger.Info("UnlockIntroSkip is set to {0}", introSkipOptions.UnlockIntroSkip);
                    var markerEnabledLibraryList = introSkipOptions.MarkerEnabledLibraryList ??
                                                   new List<EditorSelectOption>();
                    var markerEnabledLibraryScope = string.Join(", ",
                        introSkipOptions.MarkerEnabledLibraryScope
                            ?.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(v =>
                                markerEnabledLibraryList
                                    .FirstOrDefault(option => option.Value == v)?.Name) ?? Enumerable.Empty<string>());
                    Logger.Info("MarkerEnabledLibraryScope is set to {0}",
                        string.IsNullOrEmpty(markerEnabledLibraryScope)
                            ? markerEnabledLibraryList.Any(o => o.Value != "-1") ? "ALL" : "EMPTY"
                            : markerEnabledLibraryScope);
                    Logger.Info("IntroDetectionFingerprintMinutes is set to {0}",
                        introSkipOptions.IntroDetectionFingerprintMinutes);
                }
                _currentUnlockIntroSkip = introSkipOptions.UnlockIntroSkip;
            }
            FingerprintApi?.UpdateLibraryPathsInScope();
            FingerprintApi?.UpdateLibraryIntroDetectionFingerprintLength();

            if (experienceOptions != null)
            {
                if (!suppress)
                {
                    Logger.Info("MergeMultiVersion is set to {0}", experienceOptions.MergeMultiVersion);
                    Logger.Info("MergeMoviesPreference is set to {0}",
                        EnumExtensions.GetDescription(experienceOptions.MergeMoviesPreference));

                    var suppressPluginUpdates = experienceOptions.SuppressPluginUpdates;
                    Logger.Info("SuppressPluginUpdates is set to {0}",
                        string.IsNullOrWhiteSpace(suppressPluginUpdates) ? "EMPTY" : suppressPluginUpdates);
                    Logger.Info("EnableDeepDelete is set to {0}",
                        experienceOptions.EnableDeepDelete);
                    // 老配置反序列化后该节点可能缺失，用 ?. 兜底避免保存设置时 NRE
                    Logger.Info("NoBoxsetsAutoCreation is set to {0}",
                        options.UIFunctionOptions?.NoBoxsetsAutoCreation == true);
                }
                _currentMergeMultiVersion = experienceOptions.MergeMultiVersion;
            }

            if (suppress) _currentSuppressOnOptionsSaved = false;

            // 用户可能在保存设置前刚启用了某个第三方插件，重新解析一次 MovieDb provider
            ThirdPartyPluginApi.ResetCache();

            // 代理开关是即时生效的：保存后重新决定 patch / unpatch
            if (!suppress)
            {
                // 保存时真的经代理发一次请求，结果直接显示在 ProxyServerStatus（沿用社区原版做法）
                RefreshProxyStatus(options.NetworkOptions);
            }

            EnableProxyServer.Instance?.Apply();

            // 插件更新屏蔽同样是即时生效的：改完名单保存就重挂 / 摘掉补丁
            SuppressPluginUpdate.Instance?.Apply();

            // 隐藏合集媒体库：开关即时生效，关掉时把两个前缀都摘掉，合集库恢复正常显示/创建
            NoBoxsetsAutoCreation.Instance?.Apply();

            // 深度删除：开关即时生效，关掉时摘掉 DeleteItem 的 prefix / finalizer
            EnableDeepDelete.Instance?.Apply();

            // 中文搜索：从开变关时不能直接停，必须标记「下次启动恢复官方 tokenizer 并重建索引」，
            // 否则 fts_search9 会指向一个已不存在的 simple 分词器，搜索直接失效
            var searchOptions = options.SearchEnhanceOptions;
            if (searchOptions != null)
            {
                var enhanceChineseSearch = searchOptions.EnhanceChineseSearch;

                // 仅在用户主动关闭开关（!suppress）时标记恢复官方分词器；
                // 启动期内部失败回滚（ResetOptions，suppress == true）未曾改库，不应误触发 Restore。
                if (!suppress && _currentEnhanceChineseSearch && !enhanceChineseSearch &&
                    !searchOptions.EnhanceChineseSearchRestore)
                {
                    _currentEnhanceChineseSearch = false;
                    EnhanceChineseSearch.MarkRestoreRequired();
                }
                else
                {
                    _currentEnhanceChineseSearch = enhanceChineseSearch;
                }
            }

            base.OnOptionsSaved(options);
        }

        protected override PluginOptions OnBeforeShowUI(PluginOptions options)
        {
            // 老配置里 StatusItem 的 Caption/StatusText 可能是 null，
            // GenericEdit 会把它渲染成字面量 "undefined"；显示前兜底成空串
            var proxyStatus = options.NetworkOptions?.ProxyServerStatus;
            if (proxyStatus != null)
            {
                if (proxyStatus.Caption == null) proxyStatus.Caption = string.Empty;
                if (proxyStatus.StatusText == null) proxyStatus.StatusText = string.Empty;
            }

            options.Disclaimer.Clear();
            options.Disclaimer.Add(
                new GenericListItem
                {
                    PrimaryText = Resources.DisclaimerButtonText,
                    Icon = IconNames.privacy_tip,
                    IconMode = ItemListIconMode.SmallRegular,
                    HyperLink = "https://github.com/sjtuross/StrmAssistant#%E5%A3%B0%E6%98%8E"
                });

            if (options.ShowConflictPluginLoadedStatus)
            {
                options.ConflictPluginLoadedStatus.Caption = Resources
                    .PluginOptions_IncompatibleMessage_Please_uninstall_the_conflict_plugin_Strm_Extract;
                options.ConflictPluginLoadedStatus.StatusText = string.Empty;
                options.ConflictPluginLoadedStatus.Status = ItemStatus.Warning;
            }
            else
            {
                options.ConflictPluginLoadedStatus.Caption = string.Empty;
                options.ConflictPluginLoadedStatus.StatusText = string.Empty;
                options.ConflictPluginLoadedStatus.Status = ItemStatus.None;
            }

            // 第三方插件状态：让「装了哪个版本、哪块功能会受影响」在设置页直接可见，
            // 避免 MovieDb 之类升级后功能静默失效却查不到原因
            options.ThirdPartyPluginStatus.Clear();
            foreach (var pluginInfo in ThirdPartyPluginApi.GetLoadedPlugins())
            {
                var conflict = pluginInfo.IsLoaded && pluginInfo.IsWarning;
                var primaryText = pluginInfo.IsLoaded
                    ? $"{pluginInfo.Name} {pluginInfo.Version}"
                    : $"{pluginInfo.Name} - 未检测到";

                // MovieDb 是本插件唯一有代码依赖的第三方插件，把「演职人员增强是否接上」直接显示出来，
                // 这样它升级后如果 provider 改到匹配不到，设置页一眼可见，不必翻日志
                if (pluginInfo.IsLoaded && pluginInfo.Name == "MovieDb")
                {
                    var resolved = ThirdPartyPluginApi.ResolveMovieDbPersonProvider() != null;
                    primaryText += resolved ? " · 演职人员接口已匹配" : " · 演职人员接口未匹配";
                    conflict = !resolved;
                }

                options.ThirdPartyPluginStatus.Add(new GenericListItem
                {
                    PrimaryText = primaryText,
                    SecondaryText = pluginInfo.Note,
                    Icon = conflict ? IconNames.warning : IconNames.info,
                    IconMode = ItemListIconMode.SmallRegular,
                    Status = conflict ? ItemStatus.Warning : ItemStatus.None
                });
            }

            // 插件更新屏蔽：把「填的名字到底有没有对上」摆在设置页上。
            // 写错名字保存也是成功的，不这样显示用户会以为已经在生效。
            var experienceOptions = options.ExperienceEnhanceOptions;
            experienceOptions.SuppressPluginUpdateStatus.Clear();

            SuppressPluginUpdate.DescribeMatches(experienceOptions.SuppressPluginUpdates,
                out var suppressedMatched, out var suppressedUnmatched);

            if (suppressedMatched.Count == 0 && suppressedUnmatched.Count == 0)
            {
                experienceOptions.SuppressPluginUpdateStatus.Add(new GenericListItem
                {
                    PrimaryText = "未设置需要屏蔽更新的插件",
                    Icon = IconNames.info,
                    IconMode = ItemListIconMode.SmallRegular
                });
            }
            else
            {
                foreach (var text in suppressedMatched)
                {
                    experienceOptions.SuppressPluginUpdateStatus.Add(new GenericListItem
                    {
                        PrimaryText = $"已阻止自动更新：{text}",
                        Icon = IconNames.info,
                        IconMode = ItemListIconMode.SmallRegular
                    });
                }

                foreach (var text in suppressedUnmatched)
                {
                    experienceOptions.SuppressPluginUpdateStatus.Add(new GenericListItem
                    {
                        PrimaryText = $"未匹配到插件：{text}",
                        SecondaryText = "请检查插件名或 dll 文件名是否正确。",
                        Icon = IconNames.warning,
                        IconMode = ItemListIconMode.SmallRegular,
                        Status = ItemStatus.Warning
                    });
                }
            }

            var libraries = _libraryManager.GetVirtualFolders();

            var list = new List<EditorSelectOption>();
            var listShow = new List<EditorSelectOption>();
            var listMarkerEnabled = new List<EditorSelectOption>();

            list.Add(new EditorSelectOption
            {
                Value = "-1",
                Name = Resources.Favorites,
                IsEnabled = true
            });

            listMarkerEnabled.Add(new EditorSelectOption
            {
                Value = "-1",
                Name = Resources.Favorites,
                IsEnabled = true
            });

            foreach (var item in libraries)
            {
                if (ExcludedCollectionTypes.Contains(item.CollectionType))
                {
                    continue;
                }

                var selectOption = new EditorSelectOption
                {
                    Value = item.ItemId,
                    Name = item.Name,
                    IsEnabled = true,
                };

                list.Add(selectOption);

                if (item.CollectionType == "tvshows" || item.CollectionType is null)
                {
                    listShow.Add(selectOption);

                    if (item.LibraryOptions.EnableMarkerDetection)
                    {
                        listMarkerEnabled.Add(selectOption);
                    }
                }
            }

            options.MediaInfoExtractOptions.LibraryList = list;
            options.IntroSkipOptions.LibraryList = listShow;
            options.IntroSkipOptions.MarkerEnabledLibraryList = listMarkerEnabled;

            var catchTaskList = new List<EditorSelectOption>();
            foreach (Enum item in Enum.GetValues(typeof(CatchupTask)))
            {
                var selectOption = new EditorSelectOption
                {
                    Value = item.ToString(),
                    Name = EnumExtensions.GetDescription(item),
                    IsEnabled = true,
                };

                catchTaskList.Add(selectOption);
            }

            options.GeneralOptions.CatchupTaskList = catchTaskList;

            var persistOptionList = new List<EditorRadioOption>
            {
                new EditorRadioOption
                {
                    Value = PersistMediaInfoOption.Default,
                    PrimaryText = Resources.MediaInfoExtractOptions_PersistMediaInfo_Persist_MediaInfo,
                    SecondaryText =
                        Resources
                            .MediaInfoExtractOptions_PersistMediaInfo_Persist_media_info_in_JSON_file__Default_is_OFF_
                },
                new EditorRadioOption
                {
                    Value = PersistMediaInfoOption.Restore,
                    PrimaryText = Resources.MediaInfoExtractOptions_MediaInfoRestoreMode_MediaInfo_Restore_Mode,
                    SecondaryText =
                        Resources
                            .MediaInfoExtractOptions_MediaInfoRestoreMode_Only_restore_media_info__chapters__and_video_thumbnails_from_JSON_or_BIF__skipping_extraction__Default_is_OFF_
                },
                new EditorRadioOption
                {
                    Value = PersistMediaInfoOption.None,
                    PrimaryText = Resources.PersistMediaInfoOption_None_None
                }
            };

            options.MediaInfoExtractOptions.PersistMediaInfoOptionList = persistOptionList;

            var episodeRefreshOptionList = new List<EditorSelectOption>();
            foreach (Enum item in Enum.GetValues(typeof(EpisodeRefreshOption)))
            {
                var selectOption = new EditorSelectOption
                {
                    Value = item.ToString(),
                    Name = EnumExtensions.GetDescription(item),
                    IsEnabled = true,
                };

                episodeRefreshOptionList.Add(selectOption);
            }

            options.MetadataEnhanceOptions.EpisodeRefreshOptionList = episodeRefreshOptionList;

            var introSkipPreferenceList = new List<EditorSelectOption>();
            foreach (Enum item in Enum.GetValues(typeof(IntroSkipPreference)))
            {
                var selectPreference = new EditorSelectOption
                {
                    Value = item.ToString(),
                    Name = EnumExtensions.GetDescription(item),
                    IsEnabled = true,
                };

                introSkipPreferenceList.Add(selectPreference);
            }

            options.IntroSkipOptions.IntroSkipPreferenceList = introSkipPreferenceList;

            options.AboutOptions.VersionInfoList.Clear();
            options.AboutOptions.VersionInfoList.Add(
                new GenericListItem
                {
                    PrimaryText = GetVersionHash(),
                    Icon = IconNames.info,
                    IconMode = ItemListIconMode.SmallRegular
                });

            options.AboutOptions.VersionInfoList.Add(
                new GenericListItem
                {
                    PrimaryText = Resources.Repo_Link,
                    Icon = IconNames.code,
                    IconMode = ItemListIconMode.SmallRegular,
                    HyperLink = "https://github.com/sjtuross/StrmAssistant",
                });

            options.AboutOptions.VersionInfoList.Add(
                new GenericListItem
                {
                    PrimaryText = Resources.Wiki_Link,
                    Icon = IconNames.menu_book,
                    IconMode = ItemListIconMode.SmallRegular,
                    HyperLink = "https://github.com/sjtuross/StrmAssistant/wiki",
                });

            var allUsers = LibraryApi.AllUsers;
            var userList = new List<EditorSelectOption>();
            foreach (var user in allUsers)
            {
                var selectOption = new EditorSelectOption
                {
                    Value = user.Key.InternalId.ToString(),
                    Name = (user.Value ? "\ud83d\udc51" : "\ud83d\udc64") + user.Key.Name,
                    IsEnabled = true,
                };

                userList.Add(selectOption);
            }

            options.IntroSkipOptions.UserList = userList;

            options.SearchEnhanceOptions.Initialize();

            return base.OnBeforeShowUI(options);
        }

        /// <summary>
        /// 升级兼容：在 Emby 读取配置前迁移旧版配置（ModOptions → SearchEnhanceOptions、清理旧 ModStatus）。
        /// 配置文件位置与 Emby 的 PluginOptionsStore 一致：{PluginConfigurationsPath}/{插件名}.json。
        /// 任何失败都只记录日志，不影响插件加载，且原文件保持不动。
        /// </summary>
        private void MigrateLegacyOptionsFile(IApplicationPaths applicationPaths)
        {
            string tempPath = null;
            try
            {
                var configurationPath = applicationPaths?.PluginConfigurationsPath;
                if (string.IsNullOrWhiteSpace(configurationPath)) return;

                var filePath = Path.Combine(configurationPath, Name + ".json");
                if (!File.Exists(filePath)) return;

                var originalJson = File.ReadAllText(filePath, Encoding.UTF8);
                var result = LegacyOptionsMigration.Apply(originalJson);

                foreach (var warning in result.Warnings)
                {
                    Logger.Warn("OptionsMigration - " + warning);
                }

                if (!result.Changed || string.IsNullOrEmpty(result.UpdatedJson)) return;

                // 先写同目录临时文件再原子替换，避免写到一半断电/崩溃留下半截 JSON
                tempPath = filePath + ".migrating-" + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tempPath, result.UpdatedJson, new UTF8Encoding(false));
                // File.Replace 在同目录内原子替换（备份参数传 null 不额外生成备份文件）
                File.Replace(tempPath, filePath, null);
                tempPath = null;

                foreach (var note in result.Notes)
                {
                    Logger.Info("OptionsMigration - " + note);
                }

                Logger.Info("OptionsMigration - 旧配置迁移完成并已写回: " + filePath);
            }
            catch (Exception ex)
            {
                Logger.Warn("OptionsMigration - 旧配置迁移失败，原配置文件保持不动: " + ex.Message);
            }
            finally
            {
                if (tempPath != null)
                {
                    try
                    {
                        if (File.Exists(tempPath)) File.Delete(tempPath);
                    }
                    catch
                    {
                        // 清理临时文件失败不应影响插件加载
                    }
                }
            }
        }

        /// <summary>
        /// 检测代理连通性（沿用社区原版做法：保存设置时真的经代理发一次请求）。
        /// 结果写进 ProxyServerStatus，失败不影响保存。
        /// </summary>
        private static void RefreshProxyStatus(NetworkOptions networkOptions)
        {
            if (networkOptions is null) return;

            if (!networkOptions.EnableProxyServer || string.IsNullOrWhiteSpace(networkOptions.ProxyServerUrl))
            {
                networkOptions.ResetStatus();
                return;
            }

            if (!CommonUtility.TryParseProxyUrl(networkOptions.ProxyServerUrl, out var scheme, out var host,
                    out var port, out var username, out var password))
            {
                networkOptions.ProxyServerStatus.Status = ItemStatus.Unavailable;
                networkOptions.ProxyServerStatus.Caption = Resources.ProxyServer_Unavailable;
                networkOptions.ProxyServerStatus.StatusText = "不可用";
                return;
            }

            var (isReachable, httpPing) = CommonUtility.CheckProxyReachability(scheme, host, port, username, password);

            if (isReachable)
            {
                networkOptions.ProxyServerStatus.Status = ItemStatus.Succeeded;
                networkOptions.ProxyServerStatus.Caption = Resources.ProxyServer_Available;
                networkOptions.ProxyServerStatus.StatusText =
                    httpPing.HasValue ? $"{httpPing.Value:F0} ms" : "-";
            }
            else
            {
                networkOptions.ProxyServerStatus.Status = ItemStatus.Unavailable;
                networkOptions.ProxyServerStatus.Caption = Resources.ProxyServer_Unavailable;
                networkOptions.ProxyServerStatus.StatusText = "不可用";
            }
        }

        protected override void OnCreatePageInfo(PluginPageInfo pageInfo)
        {
            pageInfo.Name = Name;
            pageInfo.DisplayName =
                Resources.ResourceManager.GetString("PluginOptions_EditorTitle_Strm_Assistant", DefaultUICulture);
            pageInfo.EnableInMainMenu = true;
            pageInfo.MenuIcon = "video_settings";

            base.OnCreatePageInfo(pageInfo);
        }

        private static string GetVersionHash()
        {
            var assembly = Assembly.GetExecutingAssembly();
            var informationalVersion = assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

            var fullVersion = assembly.GetName().Version?.ToString();

            if (informationalVersion != null)
            {
                var parts = informationalVersion.Split('+');
                var shortCommitHash = parts.Length > 1 ? parts[1].Substring(0, 7) : "n/a";
                return $"{fullVersion}+{shortCommitHash}";
            }

            return fullVersion;
        }
    }
}

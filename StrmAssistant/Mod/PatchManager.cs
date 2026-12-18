using HarmonyLib;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using StrmAssistant.Options;

namespace StrmAssistant.Mod
{
    internal enum PatchApproach
    {
        Harmony,
        Reflection,
        None
    }

    internal interface IMod
    {
    }

    /// <summary>记录某个 mod 的补丁方式；Harmony 不可用时降级为 Reflection/None。</summary>
    internal class PatchTracker
    {
        public string Name { get; }
        public Type PatchType { get; }
        public PatchApproach DefaultPatchApproach { get; }
        public PatchApproach FallbackPatchApproach { get; set; }
        public bool IsSupported { get; set; } = true;

        public PatchTracker(Type patchType, PatchApproach defaultApproach)
        {
            Name = patchType.Name;
            PatchType = patchType;
            DefaultPatchApproach = defaultApproach;
            FallbackPatchApproach = defaultApproach;
            PatchManager.Register(this);
        }
    }

    internal abstract class PatchBase<T> : IMod where T : PatchBase<T>
    {
        public static T Instance { get; private set; }

        public PatchTracker PatchTracker { get; }

        protected PatchBase()
        {
            Instance = (T)this;
            PatchTracker = new PatchTracker(typeof(T), PatchApproach.Harmony);
        }

        /// <summary>初始化：拿补丁目标方法，失败则降级，不影响其它功能。</summary>
        public void Initialize()
        {
            try
            {
                OnInitialize();
            }
            catch (Exception e)
            {
                if (Plugin.Instance.DebugMode)
                {
                    Plugin.Instance.Logger.Debug(e.Message);
                    Plugin.Instance.Logger.Debug(e.StackTrace);
                }

                Plugin.Instance.Logger.Warn($"{PatchTracker.Name} Init Failed");
                PatchTracker.FallbackPatchApproach = PatchApproach.None;
            }

            if (PatchTracker.FallbackPatchApproach != PatchApproach.None && PatchManager.HarmonyMod is null)
            {
                PatchTracker.FallbackPatchApproach = PatchApproach.Reflection;
            }
        }

        protected virtual void OnInitialize()
        {
        }

        public void Patch()
        {
            Prepare(true);
        }

        public void Unpatch()
        {
            Prepare(false);
        }

        protected abstract void Prepare(bool apply);
    }

    /// <summary>
    /// 极简版 Harmony 补丁管理，只保留本分支实际用到的能力。
    /// 完整社区版这里挂了 25 个 mod，本分支按功能逐步移植：网络代理、中文搜索增强、
    /// 插件更新屏蔽、隐藏合集媒体库、深度删除。
    /// </summary>
    internal static class PatchManager
    {
        internal static readonly Harmony HarmonyMod;
        private static readonly List<PatchTracker> Trackers = new List<PatchTracker>();
        private static readonly ConcurrentDictionary<Tuple<Type, string>, HarmonyMethod> HarmonyMethodCache =
            new ConcurrentDictionary<Tuple<Type, string>, HarmonyMethod>();

        static PatchManager()
        {
            try
            {
                HarmonyMod = new Harmony("StrmAssistantLite.mod");
            }
            catch (Exception e)
            {
                // Harmony 初始化失败不致命，调用方会降级为 Reflection/None
                Plugin.Instance?.Logger?.Warn($"Harmony Init Failed: {e.Message}");
            }
        }

        internal static void Register(PatchTracker tracker)
        {
            lock (Trackers)
            {
                Trackers.Add(tracker);
            }
        }

        internal static void Initialize()
        {
            // 构造实例即完成 PatchTracker 注册；Apply() 按当前选项决定 patch 还是 unpatch
            EnableProxyServer.Instance?.Apply();
            SuppressPluginUpdate.Instance?.Apply();
            NoBoxsetsAutoCreation.Instance?.Apply();
            EnableDeepDelete.Instance?.Apply();
        }

        internal static void InitializeMods()
        {
            // 根本性修复：这里必须真正 new 每个 mod —— PatchBase<T>.Instance 是在
            // 构造函数里赋值的，以前写成 `_ = Xxx.Instance` 只是读静态属性（此时为 null），
            // 从不实例化，导致所有 Harmony 补丁（中文搜索/代理/插件屏蔽/合集屏蔽）
            // 从 2.1.0 起从未挂上过。完整社区版 PatchManager.Initialize() 就是逐个 new。
            // 构造每个 mod 即完成 PatchTracker 注册 + Instance 赋值。
            Plugin.Instance?.Logger?.Info("Mods - Init: creating mods");
            _ = new EnableProxyServer();
            Plugin.Instance?.Logger?.Info("Mods - Init: EnableProxyServer created");
            _ = new EnhanceChineseSearch();
            Plugin.Instance?.Logger?.Info("Mods - Init: EnhanceChineseSearch created");
            _ = new SuppressPluginUpdate();
            Plugin.Instance?.Logger?.Info("Mods - Init: SuppressPluginUpdate created");
            _ = new EnableDeepDelete();
            Plugin.Instance?.Logger?.Info("Mods - Init: EnableDeepDelete created");
            _ = new NoBoxsetsAutoCreation();
            Plugin.Instance?.Logger?.Info("Mods - Init: done");
        }

        internal static bool IsModSuccess()
        {
            List<PatchTracker> snapshot;
            lock (Trackers) snapshot = Trackers.ToList();

            return snapshot.Where(t => t.IsSupported)
                .All(t => t.FallbackPatchApproach == t.DefaultPatchApproach);
        }

        /// <summary>
        /// 把目标方法复制成 stub（用于调用非公开原方法实现）。
        /// </summary>
        internal static bool ReversePatch(PatchTracker tracker, MethodBase targetMethod, string stub)
        {
            if (tracker.FallbackPatchApproach != PatchApproach.Harmony) return false;

            if (targetMethod is null)
            {
                Plugin.Instance?.Logger?.Warn($"{tracker.Name} Init Failed - reverse patch target not found");
                tracker.FallbackPatchApproach = PatchApproach.None;
                return false;
            }

            var harmonyMethod = GetHarmonyMethod(tracker.PatchType, stub);

            if (harmonyMethod != null)
            {
                try
                {
                    HarmonyMod.CreateReversePatcher(targetMethod, harmonyMethod).Patch();

                    if (Plugin.Instance?.DebugMode == true)
                    {
                        Plugin.Instance.Logger.Debug(
                            $"ReversePatch {targetMethod.DeclaringType?.Name}.{targetMethod.Name} for {tracker.Name} Success");
                    }

                    return true;
                }
                catch (Exception e)
                {
                    var reason = e.InnerException?.Message ?? e.Message;
                    Plugin.Instance?.Logger?.Warn($"{tracker.Name} ReversePatch Failed: {reason}");

                    if (Plugin.Instance?.DebugMode == true)
                    {
                        Plugin.Instance.Logger.Debug(e.Message);
                        Plugin.Instance.Logger.Debug(e.StackTrace);
                    }

                    tracker.FallbackPatchApproach = PatchApproach.Reflection;
                }
            }

            return false;
        }

        internal static bool PatchUnpatch(PatchTracker tracker, bool apply, MethodBase targetMethod,
            string prefix = null, string postfix = null, string transpiler = null, string finalizer = null)
        {
            if (tracker.FallbackPatchApproach != PatchApproach.Harmony)
            {
                if (apply)
                {
                    Plugin.Instance?.Logger?.Warn(
                        $"{tracker.Name} Patch Skipped: fallback approach is {tracker.FallbackPatchApproach}");
                }

                return false;
            }

            if (HarmonyMod is null)
            {
                if (apply)
                {
                    Plugin.Instance?.Logger?.Warn($"{tracker.Name} Patch Skipped: HarmonyMod is null");
                }

                return false;
            }

            if (targetMethod is null)
            {
                Plugin.Instance?.Logger?.Warn($"{tracker.Name} Init Failed - target method not found");
                tracker.FallbackPatchApproach = PatchApproach.None;
                return false;
            }

            try
            {
                if (apply && !IsPatched(targetMethod, tracker.PatchType))
                {
                    HarmonyMod.Patch(targetMethod,
                        GetHarmonyMethod(tracker.PatchType, prefix),
                        GetHarmonyMethod(tracker.PatchType, postfix),
                        GetHarmonyMethod(tracker.PatchType, transpiler),
                        GetHarmonyMethod(tracker.PatchType, finalizer));
                }
                else if (!apply && IsPatched(targetMethod, tracker.PatchType))
                {
                    foreach (var name in new[] { prefix, postfix, transpiler, finalizer })
                    {
                        var method = GetMethodInfo(tracker.PatchType, name);
                        if (method != null) HarmonyMod.Unpatch(targetMethod, method);
                    }
                }

                if (Plugin.Instance?.DebugMode == true)
                {
                    Plugin.Instance.Logger.Debug(
                        $"{(apply ? "Patch" : "Unpatch")} {targetMethod.DeclaringType?.Name}.{targetMethod.Name} " +
                        $"for {tracker.Name} Success");
                }

                return true;
            }
            catch (Exception e)
            {
                // 补丁失败会让整个 mod 静默失效（中文搜索开关还会被回滚），
                // 异常原因必须进常规日志，不能只在 DebugMode 才看得见。
                var reason = e.InnerException?.Message ?? e.Message;
                Plugin.Instance?.Logger?.Warn(
                    $"{tracker.Name} {(apply ? "Patch" : "Unpatch")} Failed ({targetMethod.DeclaringType?.Name}.{targetMethod.Name}): {reason}");

                if (Plugin.Instance?.DebugMode == true)
                {
                    Plugin.Instance.Logger.Debug(e.StackTrace);
                }

                tracker.FallbackPatchApproach = PatchApproach.Reflection;
            }

            return false;
        }

        private static bool IsPatched(MethodBase method, Type patchType)
        {
            if (!Harmony.GetAllPatchedMethods().Contains(method)) return false;

            var info = Harmony.GetPatchInfo(method);
            if (info is null) return false;

            return info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers)
                .Any(p => p.owner == HarmonyMod.Id && p.PatchMethod.DeclaringType == patchType);
        }

        private static HarmonyMethod GetHarmonyMethod(Type patchType, string patchMethod)
        {
            if (string.IsNullOrEmpty(patchMethod)) return null;

            return HarmonyMethodCache.GetOrAdd(Tuple.Create(patchType, patchMethod), key =>
            {
                var method = GetMethodInfo(key.Item1, key.Item2);
                return method is null ? null : new HarmonyMethod(method);
            });
        }

        private static MethodInfo GetMethodInfo(Type patchType, string patchMethod)
        {
            if (string.IsNullOrEmpty(patchMethod)) return null;
            return AccessTools.Method(patchType, patchMethod);
        }
    }
}

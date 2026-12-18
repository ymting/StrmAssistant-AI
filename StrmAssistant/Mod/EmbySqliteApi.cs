using System;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace StrmAssistant.Mod
{
    /// <summary>
    /// Emby 内部搜索与 SQLite 操作的纯反射入口。
    /// 不再编译期引用 Emby.Sqlite.dll / SQLitePCL.pretty.dll / SQLitePCLRawEx.core.dll，
    /// 这样仓库可以 100% 脱离宿主私有 DLL 独立编译（方便开源 Fork 与 GitHub Actions 自动构建）。
    ///
    /// 坑：GetJoinCommandText 有两个重载（3 参 / 5 参）。直接用 AccessTools.Method(type, name)
    /// 会因歧义抛 AmbiguousMatchException，让整个静态构造失败、四个 MethodInfo 全部为 null，
    /// 中文搜索增强因此静默失效（只有一条被吞掉的 Warn）。必须像完整社区版那样
    /// 按参数数量明确挑参数最多的那个（实际被调用的是 5 参版）。
    /// </summary>
    internal static class EmbySqliteApi
    {
        internal static readonly MethodInfo EnableJoinFtsSearch;
        internal static readonly MethodInfo GetJoinCommandText;
        internal static readonly MethodInfo CreateSearchTerm;
        internal static readonly MethodInfo CacheIdsFromTextParams;
        internal static readonly MethodInfo CreateConnection;

        private static readonly MethodInfo PrepareStatementMethod;
        private static readonly MethodInfo ExecuteMethod;
        private static readonly MethodInfo BeginTransactionMethod;
        private static readonly MethodInfo CommitTransactionMethod;
        private static readonly MethodInfo RollbackTransactionMethod;
        private static readonly object ImmediateTransactionMode;
        private static readonly MethodInfo ResultSetGetStringMethod;

        internal static bool IsSqliteHelpersReady =>
            PrepareStatementMethod != null &&
            ExecuteMethod != null &&
            BeginTransactionMethod != null &&
            CommitTransactionMethod != null &&
            RollbackTransactionMethod != null &&
            ImmediateTransactionMode != null &&
            ResultSetGetStringMethod != null;

        static EmbySqliteApi()
        {
            try
            {
                var assembly = Assembly.Load("Emby.Server.Implementations");
                var repository = assembly?.GetType("Emby.Server.Implementations.Data.SqliteItemRepository");

                // BaseSqliteRepository 不在 Emby.Server.Implementations.dll，而在 Emby.Sqlite.dll，
                // 且运行时命名空间是 Emby.Sqlite（非元数据里看到的 Emby.Server.Implementations.Data）。
                // 实测（4.9.1.90 / 4.10.1.0 / 4.10.3.0）：Emby.Sqlite.BaseSqliteRepository。
                var sqliteAssembly = Assembly.Load("Emby.Sqlite");
                var baseRepository = sqliteAssembly?.GetType("Emby.Sqlite.BaseSqliteRepository");

                if (repository is null || baseRepository is null)
                {
                    Plugin.Instance?.Logger?.Warn(
                        $"{nameof(EmbySqliteApi)} - SqliteItemRepository / BaseSqliteRepository not found " +
                        $"(repo={repository != null}, base={baseRepository != null})");
                    return;
                }

                EnableJoinFtsSearch = PickMethod(repository, "EnableJoinFtsSearch");
                // 两个重载，必须显式挑参数最多的 5 参版；裸 AccessTools.Method 会歧义抛异常
                GetJoinCommandText = PickMethod(repository, "GetJoinCommandText");
                CreateSearchTerm = PickMethod(repository, "CreateSearchTerm");
                CacheIdsFromTextParams = PickMethod(repository, "CacheIdsFromTextParams");
                // CreateConnection 有 () / (bool) / (bool, CancellationToken) 三个重载，
                // 前两个均直接转发给 2 参核心实现；优先挂载 2 参版可避免转发方法被 ARM64 JIT 内联，
                // 同时覆盖直接传入 CancellationToken 的调用方，若旧版缺失则回退到 1 参版。
                CreateConnection = PickCreateConnection(baseRepository);

                if (GetJoinCommandText is null)
                {
                    Plugin.Instance?.Logger?.Warn($"{nameof(EmbySqliteApi)} - GetJoinCommandText not found");
                }

                if (CreateConnection is null)
                {
                    Plugin.Instance?.Logger?.Warn($"{nameof(EmbySqliteApi)} - CreateConnection not found");
                }

                // 反射解析 SQLitePCL.pretty 的静态扩展方法与结果读取方法，替代编译期硬引用
                var prettyAssembly = Assembly.Load("SQLitePCL.pretty");
                var databaseConnectionType = prettyAssembly?.GetType("SQLitePCL.pretty.DatabaseConnection");
                var transactionModeType = prettyAssembly?.GetType("SQLitePCL.pretty.TransactionMode");
                var resultSetType = prettyAssembly?.GetType("SQLitePCL.pretty.IResultSet");

                if (databaseConnectionType != null)
                {
                    var staticFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                    var staticMethods = databaseConnectionType.GetMethods(staticFlags);

                    // PrepareStatement / Execute 各有 (IDatabaseConnection, string) 与 (..., ReadOnlySpan<byte>) 两个重载，
                    // 必须按第二参为 string 精确挑选，否则会触发重载歧义。
                    PrepareStatementMethod = staticMethods.FirstOrDefault(m =>
                        m.Name == "PrepareStatement" &&
                        m.GetParameters() is { Length: 2 } p &&
                        p[1].ParameterType == typeof(string));

                    ExecuteMethod = staticMethods.FirstOrDefault(m =>
                        m.Name == "Execute" &&
                        m.GetParameters() is { Length: 2 } p &&
                        p[1].ParameterType == typeof(string));

                    BeginTransactionMethod = staticMethods.FirstOrDefault(m =>
                        m.Name == "BeginTransaction" && m.GetParameters().Length == 2);
                    CommitTransactionMethod = staticMethods.FirstOrDefault(m =>
                        m.Name == "CommitTransaction" && m.GetParameters().Length == 1);
                    RollbackTransactionMethod = staticMethods.FirstOrDefault(m =>
                        m.Name == "RollbackTransaction" && m.GetParameters().Length == 1);
                }

                if (transactionModeType != null && transactionModeType.IsEnum)
                {
                    // TransactionMode.Immediate = 1，显式转为目标枚举值以兼容 MethodInfo.Invoke 严格类型检查
                    ImmediateTransactionMode = Enum.ToObject(transactionModeType, 1);
                }

                ResultSetGetStringMethod = resultSetType?.GetMethod("GetString",
                    BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int) }, null);

                if (!IsSqliteHelpersReady)
                {
                    Plugin.Instance?.Logger?.Warn(
                        $"{nameof(EmbySqliteApi)} - SQLitePCL.pretty helpers incomplete " +
                        $"(prep={PrepareStatementMethod != null}, exec={ExecuteMethod != null}, " +
                        $"begin={BeginTransactionMethod != null}, commit={CommitTransactionMethod != null}, " +
                        $"rollback={RollbackTransactionMethod != null}, mode={ImmediateTransactionMode != null}, " +
                        $"getStr={ResultSetGetStringMethod != null})");
                }
            }
            catch (Exception e)
            {
                Plugin.Instance?.Logger?.Warn($"{nameof(EmbySqliteApi)} Init Failed: {e.Message}");
            }
        }

        internal static object PrepareStatement(object connection, string sql) =>
            InvokeMethod(PrepareStatementMethod, null, connection, sql);

        internal static void Execute(object connection, string sql) =>
            InvokeMethod(ExecuteMethod, null, connection, sql);

        internal static void BeginImmediateTransaction(object connection) =>
            InvokeMethod(BeginTransactionMethod, null, connection, ImmediateTransactionMode);

        internal static void CommitTransaction(object connection) =>
            InvokeMethod(CommitTransactionMethod, null, connection);

        internal static void RollbackTransaction(object connection) =>
            InvokeMethod(RollbackTransactionMethod, null, connection);

        internal static string GetResultSetString(object row, int index) =>
            row is null ? null : InvokeMethod(ResultSetGetStringMethod, row, index) as string;

        private static object InvokeMethod(MethodInfo method, object target, params object[] args)
        {
            if (method is null)
            {
                throw new MissingMethodException("Required SQLite reflection method is not initialized.");
            }

            try
            {
                return method.Invoke(target, args);
            }
            catch (TargetInvocationException tie)
            {
                // 还原真实 SQLite 异常类型与堆栈，避免外层只看到 TargetInvocationException
                ExceptionDispatchInfo.Capture(tie.InnerException ?? tie).Throw();
                return null;
            }
        }

        private static MethodInfo PickCreateConnection(Type baseRepository)
        {
            var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

            return baseRepository.GetMethod("CreateConnection", flags, null,
                       new[] { typeof(bool), typeof(CancellationToken) }, null)
                   ?? baseRepository.GetMethod("CreateConnection", flags, null, new[] { typeof(bool) }, null)
                   ?? PickMethod(baseRepository, "CreateConnection", 2)
                   ?? PickMethod(baseRepository, "CreateConnection", 1);
        }

        /// <summary>
        /// 按方法名取声明方法，避开 AccessTools.Method 遇到多个重载时的歧义异常。
        /// 默认取参数最多的重载；expectedParamCount 非 null 时精确取对应参数数的那个。
        /// </summary>
        private static MethodInfo PickMethod(Type type, string name, int? expectedParamCount = null)
        {
            try
            {
                var candidates = type
                    .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                BindingFlags.Static | BindingFlags.DeclaredOnly)
                    .Where(m => m.Name == name);

                return expectedParamCount.HasValue
                    ? candidates.FirstOrDefault(m => m.GetParameters().Length == expectedParamCount.Value)
                    : candidates.OrderByDescending(m => m.GetParameters().Length).FirstOrDefault();
            }
            catch (Exception e)
            {
                Plugin.Instance?.Logger?.Warn($"{nameof(EmbySqliteApi)} - pick {name} failed: {e.Message}");
                return null;
            }
        }
    }
}

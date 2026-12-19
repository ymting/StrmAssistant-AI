using System;
using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace StrmAssistant.Options
{
    /// <summary>
    /// 旧版配置兼容迁移（纯 JSON 层处理，不依赖 Emby 运行时）。
    ///
    /// 背景：
    /// 1. 早期版本（含完整社区版）把中文搜索增强配置放在根级 "ModOptions" 节里，
    ///    本分支使用独立节 "SearchEnhanceOptions"。Emby 的选项反序列化器会静默忽略
    ///    不认识的节，导致老配置里明明写着 EnhanceChineseSearch=true，代码读到的却是默认 false。
    /// 2. 旧版遗留的 ModStatus（如 Status=Warning）在功能已恢复后仍留在配置文件里，
    ///    会误导看 UI / 配置的人；本分支的 IsModSuccess 恒为 true，该状态不再有意义。
    ///
    /// 这里只做“最小改动”：保留其余所有未知字段原样不动，只迁移搜索相关的已知字段。
    /// </summary>
    internal static class LegacyOptionsMigration
    {
        internal const string LegacySearchSectionName = "ModOptions";
        internal const string SearchSectionName = "SearchEnhanceOptions";

        // 旧节里属于中文搜索增强、且新节同名的用户配置字段（只迁移这些白名单字段）
        private static readonly string[] SearchBoolProperties =
        {
            "EnhanceChineseSearch",
            "EnhanceChineseSearchRestore",
            "ExcludeOriginalTitleFromSearch"
        };

        private const string SearchScopeProperty = "SearchScope";

        // 旧节里只用于界面渲染的缓存字段：不迁移，直接随旧字段一并清理
        private static readonly string[] ObsoleteLegacyProperties =
        {
            "SearchItemTypeList",
            "IsChineseSearchSupported"
        };

        private static readonly JsonSerializerOptions OutputOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        internal sealed class MigrationResult
        {
            /// <summary>是否需要写回配置文件。</summary>
            internal bool Changed { get; set; }

            /// <summary>写回成功后才输出的提示信息。</summary>
            internal List<string> Notes { get; } = new List<string>();

            /// <summary>迁移过程中的异常提示（不影响原文件）。</summary>
            internal List<string> Warnings { get; } = new List<string>();

            /// <summary>迁移后的完整 JSON；未变更时为 null。</summary>
            internal string UpdatedJson { get; set; }
        }

        /// <summary>
        /// 对配置文件 JSON 文本执行迁移（纯函数，不读写磁盘，便于单元测试）。
        /// 任何一步失败都只记录警告并保持对应内容不变，绝不破坏原配置。
        /// </summary>
        internal static MigrationResult Apply(string originalJson)
        {
            var result = new MigrationResult();
            if (string.IsNullOrWhiteSpace(originalJson)) return result;

            JsonObject root;
            try
            {
                root = JsonNode.Parse(originalJson, nodeOptions: null, documentOptions: new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                }) as JsonObject;
            }
            catch (Exception ex) when (ex is JsonException || ex is ArgumentException)
            {
                result.Warnings.Add("配置文件不是合法的 JSON 对象，跳过迁移并保持原文件不动: " + ex.Message);
                return result;
            }

            if (root == null)
            {
                result.Warnings.Add("配置文件根节点不是 JSON 对象，跳过迁移并保持原文件不动。");
                return result;
            }

            bool changed = false;

            try
            {
                changed |= MigrateSearchSection(root, result);
            }
            catch (Exception ex)
            {
                result.Warnings.Add("迁移旧搜索配置节失败，该部分保持原样: " + ex.Message);
            }

            try
            {
                changed |= ClearStaleModState(root, result);
            }
            catch (Exception ex)
            {
                result.Warnings.Add("清理旧 ModStatus 状态失败，该部分保持原样: " + ex.Message);
            }

            if (changed)
            {
                result.Changed = true;
                result.UpdatedJson = root.ToJsonString(OutputOptions);
            }

            return result;
        }

        /// <summary>
        /// 把旧 ModOptions 节中白名单内的搜索字段迁移到 SearchEnhanceOptions。
        /// 新节已存在同名字段时以新节为准，只补充新节缺失的字段。
        /// </summary>
        private static bool MigrateSearchSection(JsonObject root, MigrationResult result)
        {
            var legacyKey = FindKey(root, LegacySearchSectionName);
            if (legacyKey == null) return false;

            if (!(root[legacyKey] is JsonObject legacy))
            {
                result.Warnings.Add("旧配置节 ModOptions 不是 JSON 对象，跳过搜索配置迁移。");
                return false;
            }

            // 先挑出旧节里存在、且类型合法的可迁移字段
            var usable = new List<KeyValuePair<string, string>>(); // propertyName -> actual legacy key
            foreach (var property in SearchBoolProperties)
            {
                var key = FindKey(legacy, property);
                if (key == null) continue;

                var value = legacy[key];
                if (value is JsonValue jsonValue && jsonValue.TryGetValue<bool>(out _))
                {
                    usable.Add(new KeyValuePair<string, string>(property, key));
                }
                else
                {
                    result.Warnings.Add($"旧配置字段 ModOptions.{key} 类型异常（不是布尔值），已忽略并原样保留。");
                }
            }

            var scopeKey = FindKey(legacy, SearchScopeProperty);
            if (scopeKey != null)
            {
                var value = legacy[scopeKey];
                if (value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out _))
                {
                    usable.Add(new KeyValuePair<string, string>(SearchScopeProperty, scopeKey));
                }
                else
                {
                    result.Warnings.Add($"旧配置字段 ModOptions.{scopeKey} 类型异常（不是字符串），已忽略并原样保留。");
                }
            }

            if (usable.Count == 0)
            {
                // 没有任何可迁移的搜索字段：只清理界面缓存字段，旧节本身的其它数据原样保留
                return RemoveObsoleteLegacyFields(root, legacyKey, legacy, result);
            }

            var newKey = FindKey(root, SearchSectionName);
            JsonObject target;
            if (newKey != null && root[newKey] is JsonObject existing)
            {
                target = existing;
            }
            else if (newKey == null || root[newKey] == null)
            {
                // 新节缺失或为 null：新建一个，待迁移字段写入后由 Emby 反序列化到默认对象
                if (newKey != null) root.Remove(newKey);
                target = new JsonObject();
                root[SearchSectionName] = target;
            }
            else
            {
                result.Warnings.Add("新配置节 SearchEnhanceOptions 不是 JSON 对象，跳过搜索配置迁移。");
                return false;
            }

            var copied = new List<string>();
            var keptNew = new List<string>();
            foreach (var pair in usable)
            {
                var newPropertyKey = FindKey(target, pair.Key);
                if (newPropertyKey == null)
                {
                    target[pair.Key] = legacy[pair.Value].DeepClone();
                    copied.Add(pair.Key);
                }
                else
                {
                    keptNew.Add(pair.Key);
                }

                legacy.Remove(pair.Value);
            }

            // 界面缓存字段无需迁移，直接清掉，避免旧节残留无意义数据
            foreach (var obsolete in ObsoleteLegacyProperties)
            {
                var key = FindKey(legacy, obsolete);
                if (key != null) legacy.Remove(key);
            }

            if (legacy.Count == 0)
            {
                root.Remove(legacyKey);
            }

            if (copied.Count > 0)
            {
                result.Notes.Add($"检测到旧版搜索配置节 ModOptions，已迁移到 SearchEnhanceOptions：{string.Join(", ", copied)}。");
            }

            if (keptNew.Count > 0)
            {
                result.Notes.Add($"SearchEnhanceOptions 中已存在同名字段，保留新值并清理旧的 ModOptions 字段：{string.Join(", ", keptNew)}。");
            }

            if (legacy.Count > 0)
            {
                result.Notes.Add($"ModOptions 中仍有 {legacy.Count} 个不属于中文搜索增强的旧字段，已原样保留。");
            }

            return true;
        }

        private static bool RemoveObsoleteLegacyFields(JsonObject root, string legacyKey, JsonObject legacy,
            MigrationResult result)
        {
            bool changed = false;
            foreach (var obsolete in ObsoleteLegacyProperties)
            {
                var key = FindKey(legacy, obsolete);
                if (key == null) continue;
                legacy.Remove(key);
                changed = true;
            }

            if (!changed) return false;

            if (legacy.Count == 0)
            {
                root.Remove(legacyKey);
            }

            result.Notes.Add("已清理旧配置节 ModOptions 中的界面缓存字段（无搜索开关可迁移）。");
            return true;
        }

        /// <summary>
        /// 清理旧版遗留的 ModStatus（例如 Status=Warning 的“魔改失败”提示）。
        /// 仅当它确实处于非默认状态时才删除该属性，删除后 Emby 会用全新的默认 StatusItem（None）。
        /// </summary>
        private static bool ClearStaleModState(JsonObject root, MigrationResult result)
        {
            bool changed = false;

            var statusKey = FindKey(root, "ModStatus");
            if (statusKey != null)
            {
                var node = root[statusKey];
                bool stale;

                if (node == null)
                {
                    stale = true;
                }
                else if (node is JsonObject status)
                {
                    stale = IsStaleModStatus(status);
                }
                else
                {
                    stale = true;
                }

                if (stale)
                {
                    root.Remove(statusKey);
                    result.Notes.Add("检测到旧版遗留的 ModStatus 状态标记（功能恢复后仍为 Warning 等旧值），已清除，将使用默认 None。");
                    changed = true;
                }
            }

            // IsModSuccess 在本分支是只读计算属性（恒为 true），旧的 false 值没有意义
            var successKey = FindKey(root, "IsModSuccess");
            if (successKey != null)
            {
                var node = root[successKey];
                var isTrue = node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
                if (!isTrue)
                {
                    root.Remove(successKey);
                    result.Notes.Add("检测到旧版遗留的 IsModSuccess=false 标记，已清除（当前版本该值由代码计算）。");
                    changed = true;
                }
            }

            return changed;
        }

        private static bool IsStaleModStatus(JsonObject status)
        {
            foreach (var textProperty in new[] { "Caption", "StatusText" })
            {
                var textKey = FindKey(status, textProperty);
                if (textKey == null) continue;
                var textNode = status[textKey];
                if (textNode is JsonValue textValue && textValue.TryGetValue<string>(out var text) &&
                    !string.IsNullOrWhiteSpace(text))
                {
                    return true;
                }
            }

            var statusFieldKey = FindKey(status, "Status");
            if (statusFieldKey == null) return false;

            var statusNode = status[statusFieldKey];
            if (statusNode == null) return false;

            if (statusNode is JsonValue value)
            {
                // Emby 的序列化器可能把枚举写成数字，也可能写成字符串
                if (value.TryGetValue<int>(out var number)) return number != 0;
                if (value.TryGetValue<string>(out var text))
                {
                    return !(string.IsNullOrWhiteSpace(text) ||
                             string.Equals(text, "None", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(text, "0", StringComparison.Ordinal));
                }
                if (value.TryGetValue<bool>(out var flag)) return flag;
                return true;
            }

            return true;
        }

        /// <summary>先精确匹配属性名，再回退到大小写不敏感匹配（实际修改时使用返回的真实 key）。</summary>
        private static string FindKey(JsonObject obj, string name)
        {
            foreach (var pair in obj)
            {
                if (string.Equals(pair.Key, name, StringComparison.Ordinal)) return pair.Key;
            }

            foreach (var pair in obj)
            {
                if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)) return pair.Key;
            }

            return null;
        }
    }
}

using System;
using System.Text;
using System.Text.RegularExpressions;

namespace KoePilot.Windows
{
    // Detects references to API keys, access tokens, and credential-management
    // controls/titles in both Chinese and English (including camelCase/snake_case
    // automation IDs like "newApiKey" or window titles like "API Keys - DeepSeek"),
    // while avoiding false positives on harmless UI words ("keyboard", "hotkey",
    // "API documentation", "primary key").
    internal static class ApiAccess
    {
        static readonly Regex EnglishKeyTerm = new Regex(
            @"(?<![a-z0-9])(?:" +
            @"api[\s_\-\.]*keys?|" +
            @"access[\s_\-\.]*(?:keys?|tokens?)|" +
            @"secret[\s_\-\.]*(?:keys?|tokens?)|" +
            @"private[\s_\-\.]*keys?|" +
            @"auth[\s_\-\.]*tokens?|" +
            @"bearer[\s_\-\.]*tokens?|" +
            @"client[\s_\-\.]*secrets?|" +
            @"personal[\s_\-\.]*access[\s_\-\.]*tokens?|" +
            @"session[\s_\-\.]*tokens?|" +
            @"refresh[\s_\-\.]*tokens?|" +
            @"ssh[\s_\-\.]*keys?|" +
            @"sk-(?:proj-|live-|test-)?[a-z0-9_\-]{8,}|" +
            @"gh[pousr]_[a-z0-9_]{12,}" +
            @")(?![a-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(80));

        static readonly Regex ChineseKeyTerm = new Regex(
            @"(?:api[\s_\-\.]*(?:密钥|秘钥|令牌|口令|凭证|凭据)|" +
            @"(?:创建|新建|生成|申请|开通|复制|查看|导出|重置|删除|泄露)\s*(?:api\s*key|密钥|秘钥|访问令牌|私[钥匙]))",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(80));

        internal static bool MentionsKey(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return false;
            string norm = value.Normalize(NormalizationForm.FormKC);
            // Split camelCase / PascalCase automation IDs (e.g. "newApiKey" -> "new Api Key",
            // "btnCopyAPIKey" -> "btn Copy API Key") so word boundaries match reliably.
            string spaced = Regex.Replace(norm, @"(?<=[a-z])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", " ");
            return EnglishKeyTerm.IsMatch(spaced) || ChineseKeyTerm.IsMatch(spaced);
        }
    }
}

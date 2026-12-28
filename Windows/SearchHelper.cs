using System;
using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace KoePilot.Windows
{
    internal sealed class AutocompleteCheck
    {
        public bool CanStrip;
        public string Reason = "";
        public int ValueLength;
        public int SelectionLocation;
        public int SelectionLength;
    }

    // Address-bar & search-box readback verification + trailing inline autocomplete detection.
    // Ported from AirCue macOS v0.3.1 Search.swift (commit 668e84e).
    internal static class SearchHelper
    {
        static readonly char[] InvisibleChars = { '\u200B', '\uFEFF' };

        static string TrimEdge(string value)
        {
            if (String.IsNullOrEmpty(value)) return "";
            return value.Trim().Trim(InvisibleChars).Trim();
        }

        public static bool QueryMatches(string text, string expected)
        {
            string target = TrimEdge(expected);
            return target.Length > 0 && String.Equals(TrimEdge(text), target, StringComparison.Ordinal);
        }

        // Strictly verifies that [selStart, selStart+selLen) covers ONLY a non-empty trailing
        // inline-autocomplete suffix whose unselected prefix matches `expected` verbatim
        // (no scheme/www expansion, no case drift, no mid-surrogate cut).
        public static AutocompleteCheck InspectTrailingAutocomplete(string value, int? selStart, int? selLen, string expected)
        {
            string val = value ?? "";
            int total = val.Length;
            string target = TrimEdge(expected);
            if (!selStart.HasValue || !selLen.HasValue)
                return new AutocompleteCheck { CanStrip = false, Reason = "no_sel_range", ValueLength = total, SelectionLocation = -1, SelectionLength = -1 };
            int loc = selStart.Value;
            int len = selLen.Value;
            if (loc < 0 || len < 0)
                return new AutocompleteCheck { CanStrip = false, Reason = "negative_sel", ValueLength = total, SelectionLocation = loc, SelectionLength = len };
            if (len == 0)
                return new AutocompleteCheck { CanStrip = false, Reason = "empty_sel", ValueLength = total, SelectionLocation = loc, SelectionLength = 0 };
            if (loc == 0)
                return new AutocompleteCheck { CanStrip = false, Reason = "full_or_leading_sel", ValueLength = total, SelectionLocation = 0, SelectionLength = len };
            if (loc > total || len > total - loc)
                return new AutocompleteCheck { CanStrip = false, Reason = "oob_sel", ValueLength = total, SelectionLocation = loc, SelectionLength = len };
            if (len != total - loc)
                return new AutocompleteCheck { CanStrip = false, Reason = "non_trailing_sel", ValueLength = total, SelectionLocation = loc, SelectionLength = len };
            if (loc > 0 && loc < total && Char.IsHighSurrogate(val[loc - 1]) && Char.IsLowSurrogate(val[loc]))
                return new AutocompleteCheck { CanStrip = false, Reason = "split_boundary", ValueLength = total, SelectionLocation = loc, SelectionLength = len };
            if (target.Length == 0)
                return new AutocompleteCheck { CanStrip = false, Reason = "empty_query", ValueLength = total, SelectionLocation = loc, SelectionLength = len };

            string prefix = val.Substring(0, loc).Trim(InvisibleChars);
            if (String.Equals(prefix, target, StringComparison.Ordinal))
                return new AutocompleteCheck { CanStrip = true, Reason = "trailing_autocomplete", ValueLength = total, SelectionLocation = loc, SelectionLength = len };

            string lowerPrefix = prefix.ToLowerInvariant();
            string lowerTarget = target.ToLowerInvariant();
            string reason;
            if (lowerPrefix == lowerTarget) reason = "case_diff";
            else if (lowerPrefix.StartsWith("https://", StringComparison.Ordinal) || lowerPrefix.StartsWith("http://", StringComparison.Ordinal)) reason = "scheme_prefix";
            else if (lowerPrefix.StartsWith("www.", StringComparison.Ordinal)) reason = "www_prefix";
            else reason = "prefix_mismatch";
            return new AutocompleteCheck { CanStrip = false, Reason = reason, ValueLength = total, SelectionLocation = loc, SelectionLength = len };
        }

        public static bool IsBrowserProcess(string processName)
        {
            string p = (processName ?? "").Trim().ToLowerInvariant();
            return p == "msedge" || p == "chrome" || p == "firefox" || p == "brave" || p == "opera" ||
                p == "vivaldi" || p == "arc" || p == "360chrome" || p == "qqbrowser" || p == "ucbrowser";
        }

        public static string NormalizeNavigateUrl(string raw)
        {
            string s = (raw ?? "").Trim();
            if (s.Length == 0) return null;
            if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                try { return AppCatalog.ValidateSafeWebUrl(s).AbsoluteUri; }
                catch (Exception) { return null; }
            }
            if (s.IndexOf("://", StringComparison.Ordinal) >= 0) return null; // Reject http://, javascript:, file://, etc.
            if (s.Contains(".") && s.IndexOfAny(new[] { ' ', '\t', '\r', '\n' }) < 0)
            {
                try { return AppCatalog.ValidateSafeWebUrl("https://" + s).AbsoluteUri; }
                catch (Exception) { return null; }
            }
            return null;
        }

        internal sealed class Reading
        {
            public string Value;
            public int? SelectionStart, SelectionLength;
        }

        // Read only the edit previously bound by the caller. Matching the
        // selected string alone is insufficient when the text repeats.
        internal static Reading ReadEdit(AutomationElement edit, string query = null)
        {
            if (edit == null || edit.Current.IsPassword) return null;
            var result = new Reading();
            object pattern;
            if (edit.TryGetCurrentPattern(ValuePattern.Pattern, out pattern))
            {
                var value = ((ValuePattern)pattern).Current;
                if (value.IsReadOnly) return null;
                result.Value = value.Value;
                // A readable value suffices for initial binding and exact matches.
                // Query TextPattern only for fallback or a possible inline suffix.
                if (result.Value != null && (query == null || QueryMatches(result.Value, query))) return result;
            }
            if (edit.TryGetCurrentPattern(TextPattern.Pattern, out pattern))
            {
                var text = (TextPattern)pattern;
                var whole = text.DocumentRange;
                if (result.Value == null) result.Value = whole.GetText(1025);
                if (result.Value == null || result.Value.Length > 1024) return null;
                if (query == null || QueryMatches(result.Value, query) ||
                    text.SupportedTextSelection == SupportedTextSelection.None) return result;
                var ranges = text.GetSelection();
                if (ranges != null && ranges.Length == 1 &&
                    ranges[0].CompareEndpoints(TextPatternRangeEndpoint.End, whole, TextPatternRangeEndpoint.End) == 0)
                {
                    var left = whole.Clone();
                    left.MoveEndpointByRange(TextPatternRangeEndpoint.End, ranges[0], TextPatternRangeEndpoint.Start);
                    string prefix = left.GetText(1025), suffix = ranges[0].GetText(1025);
                    if (prefix != null && suffix != null && String.Equals(prefix + suffix, result.Value, StringComparison.Ordinal))
                    {
                        result.SelectionStart = prefix.Length;
                        result.SelectionLength = suffix.Length;
                    }
                }
            }
            return result.Value == null || result.Value.Length > 1024 ? null : result;
        }
    }
}

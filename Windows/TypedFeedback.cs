using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace KoePilot.Windows
{
    // Only retain the control identity and whether the requested value matched.
    // A field's actual contents must never enter frame history or the timeline.
    internal sealed class TypedFeedback
    {
        readonly int[] id;
        readonly bool matches;

        TypedFeedback(int[] id, bool matches)
        {
            this.id = id;
            this.matches = matches;
        }

        internal static bool Eligible(AgentAction action)
        {
            return action != null && action.Kind == "type" && !action.PressEnter &&
                !String.IsNullOrWhiteSpace(action.Text);
        }

        internal static TypedFeedback Sample(AgentAction action, int[] id, string value)
        {
            if (!Eligible(action) || id == null || id.Length == 0 || value == null) return null;
            return new TypedFeedback(id, String.Equals(value, action.Text, StringComparison.Ordinal));
        }

        internal static bool Confirmed(TypedFeedback before, TypedFeedback after)
        {
            return before != null && after != null && !before.matches && after.matches &&
                before.id.SequenceEqual(after.id);
        }

        internal static TypedFeedback Selection(int[] id, string expected, string selected)
        {
            if (id == null || id.Length == 0 || String.IsNullOrWhiteSpace(expected) || selected == null) return null;
            return new TypedFeedback(id, String.Equals(expected, selected, StringComparison.Ordinal));
        }
    }

    internal static partial class Desktop
    {
        // Optional evidence only. Never let a stalled UIA provider hold up input
        // indefinitely or queue a backlog of reads.
        internal static TypedFeedback ReadTypedEdit(DesktopFrame frame, AgentAction action, CancellationToken token)
        {
            if (!TypedFeedback.Eligible(action) || !frame.IsFullScreen || frame.CapturedForeground == IntPtr.Zero ||
                frame.ProcessId == 0 || !controlSlot.Wait(0)) return null;
            var read = Task.Run(() => {
                try
                {
                    GuardAuto(frame, token);
                    var edit = AutomationElement.FocusedElement;
                    CheckControl(edit);
                    CheckActionTarget(edit);
                    var info = edit.Current;
                    if (info.ProcessId != frame.ProcessId || info.ControlType != ControlType.Edit ||
                        !info.HasKeyboardFocus || info.IsOffscreen || !info.IsEnabled || info.BoundingRectangle.IsEmpty)
                        return null;
                    if (action.HasPoint)
                    {
                        var point = Map(frame.Bounds, action.X, action.Y);
                        if (!info.BoundingRectangle.Contains(point.X, point.Y)) return null;
                    }
                    object raw;
                    if (!edit.TryGetCurrentPattern(ValuePattern.Pattern, out raw)) return null;
                    var pattern = ((ValuePattern)raw).Current;
                    if (pattern.IsReadOnly || edit.Current.IsPassword) return null;
                    var sample = TypedFeedback.Sample(action, edit.GetRuntimeId(), pattern.Value);
                    GuardAuto(frame, token);
                    return edit.Current.HasKeyboardFocus ? sample : null;
                }
                catch (Exception) { return null; }
                finally { controlSlot.Release(); }
            });
            return read.Wait(120, token) ? read.Result : null;
        }
    }
}

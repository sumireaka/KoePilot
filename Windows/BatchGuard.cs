using System;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace KoePilot.Windows
{
    internal static partial class Desktop
    {
        // A four-character Find match can be invisible to the full-screen
        // motion grid. Compare selection changes only in a verified Notepad
        // document. Never put the selection or document into history.
        internal static TypedFeedback ReadFindSelection(DesktopFrame frame, ActionBatch batch, CancellationToken token)
        {
            if (batch == null || batch.EditId == null || String.IsNullOrWhiteSpace(batch.Typed) ||
                !String.Equals(frame.ProcessName, "notepad", StringComparison.OrdinalIgnoreCase) ||
                !controlSlot.Wait(0)) return null;
            var read = Task.Run(() => {
                try
                {
                    GuardAuto(frame, token);
                    var edit = AutomationElement.FocusedElement;
                    if (edit == null || !edit.GetRuntimeId().SequenceEqual(batch.EditId) ||
                        edit.Current.AutomationId != "TextBox" || (edit.Current.Name != "Find" && edit.Current.Name != "查找"))
                        return null;
                    var doc = AutomationElement.FromHandle(frame.CapturedForeground).FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
                    CheckControl(doc);
                    if (doc.Current.ProcessId != frame.ProcessId || doc.Current.IsOffscreen) return null;
                    var ranges = ((TextPattern)doc.GetCurrentPattern(TextPattern.Pattern)).GetSelection();
                    if (ranges.Length != 1) return null;
                    var sample = TypedFeedback.Selection(doc.GetRuntimeId(), batch.Typed, ranges[0].GetText(batch.Typed.Length + 1));
                    GuardAuto(frame, token);
                    return sample;
                }
                catch (Exception) { return null; }
                finally { controlSlot.Release(); }
            });
            return read.Wait(180, token) ? read.Result : null;
        }

        // Early clicks are restricted to a verifiably empty edit. A generic
        // click target can only be used after a complete click + wait response.
        internal static async Task PrepareBatchClick(DesktopFrame frame, AgentAction click,
            ActionBatch batch, CancellationToken token)
        {
            batch.Check();
            Func<AutomationElement> target = () => {
                GuardAuto(frame, token);
                Point point = Map(frame.Bounds, click.X, click.Y);
                if (click.Kind == "click_element")
                {
                    var rect = ResolveElement(frame, click.ElementId).ScreenRect;
                    point = new Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
                }
                if (GetAncestor(WindowFromPoint(point), 2) != frame.CapturedForeground) throw new FocusChanged();
                var edit = InteractiveTarget(point, true);
                return edit != null && edit.Current.ControlType == ControlType.Edit ? edit : null;
            };
            var id = await Task.Run(() => {
                var edit = target();
                return edit == null ? null : BatchEditId(edit, frame, "", false);
            }, token).ConfigureAwait(false);
            if (id == null)
            {
                Decision full = await batch.Answer.ConfigureAwait(false);
                batch.Check();
                if (full.Batch != null && batch.AllowReplace && full.Batch[1].Action.Key == "ctrl+a")
                {
                    id = await Task.Run(() => {
                        var edit = target();
                        if (edit == null) return null;
                        var identity = BatchEditId(edit, frame, null, false);
                        object raw;
                        if (identity == null || edit.Current.IsPassword || edit.Current.BoundingRectangle.Height > 72 ||
                            !edit.TryGetCurrentPattern(ValuePattern.Pattern, out raw)) return null;
                        var value = ((ValuePattern)raw).Current;
                        if (value.IsReadOnly || value.Value.Length > 500 || value.Value.IndexOfAny(new[]{'\r','\n'}) >= 0) return null;
                        batch.OriginalValue = value.Value;
                        return identity;
                    }, token).ConfigureAwait(false);
                }
                if (id == null && (full.Batch == null || full.Batch[1].Action.Kind != "wait"))
                    throw new InvalidOperationException("无法核实空白输入框，已停止批量输入。");
            }
            batch.Check();
            batch.EditId = id;
        }

        static int[] BatchEditId(AutomationElement edit, DesktopFrame frame, string expected, bool focus)
        {
            CheckControl(edit);
            CheckActionTarget(edit);
            var info = edit.Current;
            if (info.ProcessId != frame.ProcessId || info.ControlType != ControlType.Edit ||
                info.IsOffscreen || !info.IsEnabled || info.BoundingRectangle.IsEmpty || focus && !info.HasKeyboardFocus)
                throw new FocusChanged();
            if (expected != null)
            {
                object raw;
                if (!edit.TryGetCurrentPattern(ValuePattern.Pattern, out raw)) return null;
                var value = ((ValuePattern)raw).Current;
                if (value.IsReadOnly || edit.Current.IsPassword || !String.Equals(value.Value, expected, StringComparison.Ordinal))
                    return null;
            }
            var id = edit.GetRuntimeId();
            return id != null && id.Length > 0 ? id : null;
        }

        // v0.6.1 5-guard form TAB protection:
        // Pre-TAB requires a focused single-line non-password edit inside the
        // same window and records its RuntimeId & bounds for sticky post-TAB check.
        internal static void PrepareBatchTab(DesktopFrame frame, ActionBatch batch, CancellationToken token)
        {
            batch.Check();
            GuardAuto(frame, token);
            var focused = AutomationElement.FocusedElement;
            if (focused == null) throw new InvalidOperationException("TAB 前未检测到聚焦的单行输入框，已停止批次。");
            CheckControl(focused);
            CheckActionTarget(focused);
            var info = focused.Current;
            if (info.ProcessId != frame.ProcessId || info.IsOffscreen || !info.IsEnabled ||
                info.IsPassword || !info.HasKeyboardFocus || info.BoundingRectangle.IsEmpty)
                throw new InvalidOperationException("TAB 前输入框焦点或权限异常，已停止批次。");
            if (info.ControlType != ControlType.Edit && info.ControlType != ControlType.ComboBox)
                throw new InvalidOperationException("批量 TAB 仅允许在单行输入框间跳转，已停止批次。");
            if (info.ControlType == ControlType.Edit && info.BoundingRectangle.Height > 72)
                throw new InvalidOperationException("多行文本区域禁止批量 TAB 跳转，已停止批次。");
            batch.TabOriginEditId = focused.GetRuntimeId();
            var r = info.BoundingRectangle;
            batch.TabOriginBounds = new Rectangle((int)r.Left, (int)r.Top, (int)r.Width, (int)r.Height);
            batch.PendingPostTabCheck = true;
        }

        // Sticky Post-TAB guard: any step after a dispatched TAB must confirm focus
        // landed on a DIFFERENT non-password single-line edit inside the same window.
        internal static void VerifyBatchPostTab(DesktopFrame frame, ActionBatch batch, CancellationToken token)
        {
            if (batch == null || !batch.PendingPostTabCheck) return;
            batch.Check();
            GuardAuto(frame, token);
            var focused = AutomationElement.FocusedElement;
            if (focused == null) throw new InvalidOperationException("TAB 后未检测到新的单行输入框焦点，已停止批次。");
            CheckControl(focused);
            CheckActionTarget(focused);
            var info = focused.Current;
            if (info.ProcessId != frame.ProcessId || info.IsOffscreen || !info.IsEnabled ||
                info.IsPassword || !info.HasKeyboardFocus || info.BoundingRectangle.IsEmpty)
                throw new InvalidOperationException("TAB 后焦点进入受保护或不可编辑区域，已停止批次。");
            if (info.ControlType != ControlType.Edit && info.ControlType != ControlType.ComboBox)
                throw new InvalidOperationException("TAB 后焦点未落入单行输入框，已停止批次。");
            var r = info.BoundingRectangle;
            var curr = new Rectangle((int)r.Left, (int)r.Top, (int)r.Width, (int)r.Height);
            Rectangle winPad = Rectangle.Inflate(frame.Bounds, 2, 2);
            if (!winPad.Contains(curr))
                throw new InvalidOperationException("TAB 后焦点超出目标窗口范围，已停止批次。");
            bool sameRect = Math.Abs(curr.X - batch.TabOriginBounds.X) <= 4 &&
                Math.Abs(curr.Y - batch.TabOriginBounds.Y) <= 4 &&
                Math.Abs(curr.Width - batch.TabOriginBounds.Width) <= 4 &&
                Math.Abs(curr.Height - batch.TabOriginBounds.Height) <= 4;
            var currId = focused.GetRuntimeId();
            bool sameId = currId != null && batch.TabOriginEditId != null && currId.SequenceEqual(batch.TabOriginEditId);
            if (sameRect || sameId || curr.Height > 72 || currId == null || currId.Length == 0)
                throw new InvalidOperationException("TAB 后焦点未移动到下一个输入框，已停止批次。");
            batch.EditId = currId;
            batch.OriginalValue = "";
            batch.PendingPostTabCheck = false;
        }

        internal static void VerifyBatchEdit(DesktopFrame frame, string expected, CancellationToken token)
        {
            var batch = frame.ActiveBatch;
            batch.Check();
            GuardAuto(frame, token);
            if (batch.PendingPostTabCheck) VerifyBatchPostTab(frame, batch, token);
            var id = BatchEditId(AutomationElement.FocusedElement, frame, expected, true);
            if (id == null || batch.EditId == null || !batch.EditId.SequenceEqual(id))
                throw new InvalidOperationException("输入框焦点或内容发生变化，已停止剩余批次。");
            GuardAuto(frame, token);
            batch.Check();
        }

        static void VerifyBatchSelection(DesktopFrame frame, CancellationToken token)
        {
            var before = frame.ActiveBatch.OriginalValue;
            VerifyBatchEdit(frame, before, token);
            if (before.Length == 0) return;
            var edit = AutomationElement.FocusedElement;
            object raw;
            if (edit == null || !edit.TryGetCurrentPattern(TextPattern.Pattern, out raw)) throw new FocusChanged();
            var selection = ((TextPattern)raw).GetSelection();
            if (selection.Length != 1 || selection[0].GetText(before.Length + 1) != before)
                throw new InvalidOperationException("无法确认已完整选中原内容，已停止重填。");
        }
    }
}

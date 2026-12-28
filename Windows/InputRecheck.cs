using System;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Automation;

namespace KoePilot.Windows
{
    internal static partial class Desktop
    {
        // Hover can recolor a button or replace its icon. Track the interactive
        // ancestor, not the pixels or the child text under the cursor.
        static AutomationElement InteractiveTarget(Point point, bool allowFocusedEdit)
        {
            var el = AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y));
            if (el == null) return null;
            CheckControl(el);
            CheckActionTarget(el);
            // In Windows 11 Notepad the UIA hit can be the document under the
            // floating Find field. Only accept an already focused edit which
            // physically covers this point and belongs to the same process.
            if (allowFocusedEdit && el.Current.ControlType == ControlType.Document)
            {
                var edit = AutomationElement.FocusedElement;
                if (edit != null && edit.Current.ControlType == ControlType.Edit && edit.Current.HasKeyboardFocus &&
                    edit.Current.ProcessId == el.Current.ProcessId && edit.Current.BoundingRectangle.Contains(point.X,point.Y))
                {
                    CheckControl(edit);
                    CheckActionTarget(edit);
                    return edit;
                }
            }
            for (int depth = 0; el != null && depth < 4; depth++)
            {
                var type = el.Current.ControlType;
                if (ShortRole(type) != null) return el;
                if (type == ControlType.Window || type == ControlType.Pane || type == ControlType.Document) break;
                el = TreeWalker.ControlViewWalker.GetParent(el);
            }
            return null;
        }

        static int[] ReadPressTarget(Point point, out IntPtr hit, bool allowFocusedEdit = false)
        {
            hit = WindowFromPoint(point);
            IntPtr root = GetAncestor(hit, 2);
            if (root == IntPtr.Zero) throw new FocusChanged();
            CheckForegroundNotSensitive(root);
            try
            {
                var el = InteractiveTarget(point, allowFocusedEdit);
                return el == null ? null : el.GetRuntimeId();
            }
            catch (InvalidOperationException) { throw; }
            catch (Exception) { } // For non-UIA surfaces retain the native hit window.
            return null;
        }

        internal static bool SamePressTarget(IntPtr hit, int[] id, IntPtr currentHit, int[] currentId)
        {
            return hit != IntPtr.Zero && hit == currentHit &&
                (id == null ? currentId == null : currentId != null && id.SequenceEqual(currentId));
        }

        static Action PressGuard(DesktopFrame frame, Point target, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            IntPtr hit;
            bool editBound = frame.ActiveBatch != null && frame.ActiveBatch.EditId != null;
            var id = ReadPressTarget(target, out hit, editBound);
            return () => {
                CheckAfterMove(frame, target, token);
                IntPtr currentHit;
                var currentId = ReadPressTarget(target, out currentHit, editBound);
                if (!SamePressTarget(hit, id, currentHit, currentId)) throw new FocusChanged();
                if (frame.ActiveBatch != null)
                {
                    frame.ActiveBatch.Check();
                    var expected = frame.ActiveBatch.EditId;
                    if (GetAncestor(currentHit, 2) != frame.CapturedForeground ||
                        expected != null && (currentId == null || !expected.SequenceEqual(currentId))) throw new FocusChanged();
                }
                // The UIA provider may have blocked while the user took over.
                CheckAfterMove(frame, target, token);
            };
        }

        internal static void RequireCloseMatch(DestructiveSnapshot expected, DestructiveSnapshot current,
            CloseTarget kind, IntPtr foreground, bool requireForeground)
        {
            if (expected == null || !expected.SameTarget(current, kind == CloseTarget.Tab ? kind : CloseTarget.Window) ||
                (requireForeground && foreground != expected.Window)) throw new FocusChanged();
        }

        internal static bool MatchesCloseApp(string process, string query)
        {
            if (String.IsNullOrWhiteSpace(process) || String.IsNullOrWhiteSpace(query)) return false;
            string name = query.Trim();
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
            if (name.Equals("Google Chrome", StringComparison.OrdinalIgnoreCase)) name = "chrome";
            if (name.Equals("Microsoft Edge", StringComparison.OrdinalIgnoreCase)) name = "edge";
            return AppCatalog.ExpandAliases(name).Contains(process, StringComparer.OrdinalIgnoreCase);
        }

        internal static bool DidTabChange(DestructiveSnapshot before, DestructiveSnapshot after)
        {
            return before.SameTarget(after, CloseTarget.Window) && !String.IsNullOrEmpty(after.Title) &&
                !before.SameTarget(after, CloseTarget.Tab);
        }

        static void CheckCloseWindow(IntPtr hwnd)
        {
            var cls = new StringBuilder(128);
            if (hwnd == IntPtr.Zero || IsOwnWindow(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd) ||
                GetClassName(hwnd, cls, cls.Capacity) == 0) throw new FocusChanged();
            switch (cls.ToString())
            {
                case "Progman": case "WorkerW": case "Shell_TrayWnd": case "Shell_SecondaryTrayWnd":
                    throw new InvalidOperationException("不能关闭桌面或任务栏。");
            }
            CheckForegroundNotSensitive(hwnd);
        }
    }
}

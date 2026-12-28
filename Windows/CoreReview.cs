using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    // Same wire format and C ABI as Core/src/lib.rs. No model-controlled
    // permission, executable path, strict flag, process name or target role.
    internal static class CoreReview
    {
#if AIR_CUE_CORE
        internal static readonly bool Included = true;
#else
        internal static readonly bool Included = false;
#endif
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [DllImport("cptdive_core.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        static extern IntPtr cpt_validate(byte[] source, UIntPtr length);
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [DllImport("cptdive_core.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        static extern IntPtr cpt_review(byte[] source, UIntPtr length);
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [DllImport("cptdive_core.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        static extern void cpt_free(IntPtr result);

        internal static object ToAction(AgentAction a)
        {
            switch (a.Kind)
            {
                case "click": case "double_click": case "right_click":
                    return new { kind="click", x=a.X, y=a.Y, count=a.Kind=="double_click" ? 2 : 1,
                        button=a.Kind=="right_click" ? "right" : "left" };
                case "click_element": return new { kind="click_element", id=a.ElementId };
                case "drag": return new { kind="drag", @from=new { x=a.X, y=a.Y }, to=new { x=a.X2, y=a.Y2 }, duration_ms=300 };
                case "move": return new { kind="move", x=a.X, y=a.Y };
                case "follow":
                {
                    var map = new Dictionary<string, object> {
                        { "kind", "follow" },
                        { "x", a.X },
                        { "y", a.Y },
                        { "hold", a.Hold }
                    };
                    if (a.Width > 0) map["w"] = a.Width;
                    if (a.Height > 0) map["h"] = a.Height;
                    if (a.Delta > 0) map["duration_ms"] = a.Delta;
                    if (!String.IsNullOrEmpty(a.Label)) map["label"] = a.Label;
                    return map;
                }
                case "scroll": return new { kind="scroll", x=a.X, y=a.Y, dy=a.Delta*120 };
                case "type": return new { kind="text", text=a.Text };
                case "search": return new { kind="search", text=a.Text, scope=String.IsNullOrEmpty(a.Scope) ? "app" : a.Scope,
                    site=String.IsNullOrEmpty(a.Site) ? null : a.Site };
                case "close": return new { kind="close", close_target=String.IsNullOrEmpty(a.CloseTarget) ? "window" : a.CloseTarget, app=a.Text };
                case "key":
                {
                    var keys = (a.Key ?? "").ToUpperInvariant().Split('+')
                        .Select(k => k == "CTRL" ? "CMD" : k == "ENTER" ? "RETURN" : k).ToArray();
                    if (a.HoldMs > 0) return new { kind="key", keys=keys, hold_ms=a.HoldMs };
                    return new { kind="key", keys=keys };
                }
                case "wait": return new { kind="wait", ms=a.Delta };
                case "open_app": return new { kind="activate", app=a.Text };
                case "open_url": return new { kind="search", text=a.Text, scope="navigate" };
                default: return null;
            }
        }

        internal static string ValidateAction(AgentAction action)
        {
            object data = ToAction(action);
            if (data == null) return "未知操作，已停止。";
            if (!Included) return null;
            try
            {
                var json = new JavaScriptSerializer();
                byte[] bytes = Encoding.UTF8.GetBytes(json.Serialize(data));
                IntPtr ptr = cpt_validate(bytes, (UIntPtr)bytes.Length);
                if (ptr == IntPtr.Zero) return "原版安全内核无法校验该动作。";
                try
                {
                    int size = 0;
                    while (size < 4096 && Marshal.ReadByte(ptr, size) != 0) size++;
                    if (size >= 4096) return "原版安全内核校验响应异常。";
                    var raw = new byte[size];
                    Marshal.Copy(ptr, raw, 0, size);
                    var result = json.DeserializeObject(Encoding.UTF8.GetString(raw)) as Dictionary<string, object>;
                    if (result != null && result.ContainsKey("action") && !result.ContainsKey("error"))
                        return null;
                    object errObj;
                    if (result != null && result.TryGetValue("error", out errObj) && errObj is string && ((string)errObj).Length > 0)
                        return (string)errObj;
                    return "动作参数不符合本机限制。";
                }
                finally { cpt_free(ptr); }
            }
            catch (Exception) { return "原版安全内核无法校验该动作。"; }
        }

        internal static string Review(AgentAction action, bool secure, bool strict, string bundle, string role, out string risk)
        {
            risk = "high";
            object data = ToAction(action);
            if (data == null) return "未知操作，已停止。";
            if (!Included)
            {
                if (secure) return "系统安全输入不可用。";
                risk = action.Kind == "move" || action.Kind == "wait" ? "low" : "medium";
                return null;
            }
            const string unavailable = "原版安全内核无法验证这一步，已停止。请检查便携包是否完整。";
            try
            {
                var json = new JavaScriptSerializer();
                byte[] bytes = Encoding.UTF8.GetBytes(json.Serialize(new { action=data, secure, strict, bundle, role,
                    label=action.Label ?? "", expected_app=true }));
                IntPtr ptr = cpt_review(bytes, (UIntPtr)bytes.Length);
                if (ptr == IntPtr.Zero) return unavailable;
                try
                {
                    int size = 0;
                    while (size < 4096 && Marshal.ReadByte(ptr, size) != 0) size++;
                    if (size >= 4096) return unavailable;
                    var raw = new byte[size];
                    Marshal.Copy(ptr, raw, 0, size);
                    var result = json.Deserialize<Dictionary<string,string>>(Encoding.UTF8.GetString(raw));
                    risk = result["risk"];
                    if (result["decision"] == "allow") return null;
                    return String.IsNullOrEmpty(result["reason"]) ? unavailable : result["reason"];
                }
                finally { cpt_free(ptr); }
            }
            catch (Exception) { return unavailable; }
        }

        internal static string BlockReason(AgentAction action, DesktopFrame frame, bool strict)
        {
            string risk;
            string bundle = frame == null ? "" : frame.ProcessName;
            string role = frame != null && frame.Editable ? "AXTextField" : "";
            return Review(action, false, strict, bundle ?? "", role, out risk);
        }
    }
}

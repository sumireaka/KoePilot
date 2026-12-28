using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace KoePilot.Windows
{
    // Opt-in only. The second instance of this test executable owns the entire fixture.
    // No desktop copy, SendInput, cursor movement, or network request occurs in this test.
    internal static class FixtureTests
    {
        public static int Run(string[] args)
        {
            try
            {
                Guid id;
                if (args.Length == 3 && args[1] == "--host" && Guid.TryParseExact(args[2], "N", out id)
                    && Console.IsInputRedirected && Console.IsOutputRedirected)
                    return Host(id);
                if (args.Length != 1 || args[0] != "--fixture-test") return 2;
                Driver(Guid.NewGuid());
                Console.WriteLine("Fixture passed: PrintWindow, Unicode packets, stale frame, button and password guards.");
                return 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        }

        private static string Title(Guid id) { return "KoePilot fixture " + id.ToString("N"); }

        private static int Host(Guid id)
        {
            Application.EnableVisualStyles();
            using (var form = new Form { Text = Title(id), ClientSize = new Size(460, 260),
                StartPosition = FormStartPosition.CenterScreen, BackColor = Color.SteelBlue })
            using (var timer = new System.Windows.Forms.Timer { Interval = 50 })
            {
                var edit = new TextBox { Text = "KoePilot sample", Bounds = new Rectangle(20, 20, 380, 32),
                    ShortcutsEnabled = false, AllowDrop = false, ContextMenu = new ContextMenu() };
                edit.KeyDown += delegate(object sender, KeyEventArgs e) { e.SuppressKeyPress = true; };
                edit.KeyPress += delegate(object sender, KeyPressEventArgs e) { e.Handled = true; };
                form.Controls.Add(edit);
                var button = new Button { Text = "Delete item", Visible = false,
                    Bounds = new Rectangle(20, 72, 160, 36) };
                form.Controls.Add(button);
                form.Controls.Add(new Label { Text = "KoePilot  ·  Local test", AutoSize = true,
                    ForeColor = Color.White, Location = new Point(20, 190) });
                var lifetime = Stopwatch.StartNew();
                Task<string> read = null;
                form.Shown += delegate {
                    form.TopMost = true;
                    form.Activate();
                    edit.Focus();
                    form.Refresh();
                    Console.WriteLine("ready");
                    read = Task.Run(() => Console.ReadLine());
                    timer.Start();
                };
                timer.Tick += delegate {
                    if (lifetime.Elapsed.TotalSeconds > 30) { form.Close(); return; }
                    if (!read.IsCompleted) return;
                    switch (read.Result)
                    {
                        case "change": form.BackColor = Color.OrangeRed; break;
                        case "button": button.Show(); button.Focus(); break;
                        case "password": edit.PasswordChar = '*'; edit.Focus(); break;
                        default: form.Close(); return; // EOF also closes the window.
                    }
                    form.Refresh();
                    Console.WriteLine("ready");
                    read = Task.Run(() => Console.ReadLine());
                };
                Application.Run(form);
            }
            return 0;
        }

        internal static void Ready(Process host, string command)
        {
            if (command != null) host.StandardInput.WriteLine(command);
            Task<string> response = host.StandardOutput.ReadLineAsync();
            if (!response.Wait(6000) || response.Result != "ready")
                throw new Exception("Fixture did not report ready.");
            Thread.Sleep(250); // Allow window animations and accessibility providers to settle.
        }

        private static void RequireForeground(Process host, Guid id, IntPtr target)
        {
            host.Refresh();
            if (host.HasExited || target == IntPtr.Zero || target != host.MainWindowHandle ||
                host.MainWindowTitle != Title(id) || target != Desktop.Foreground())
                throw new Exception("Fixture lost focus. No other window will be captured or activated. Test target " +
                    target + ", host " + host.MainWindowHandle + ", foreground " + Desktop.Foreground());
        }

        internal static Process StartHost(Guid id)
        {
            var start = new ProcessStartInfo(typeof(FixtureTests).Assembly.Location,
                "--fixture-test --host " + id.ToString("N")) {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true,
                RedirectStandardOutput = true
            };
            return Process.Start(start);
        }

        private static void Driver(Guid id)
        {
            using (Process host = StartHost(id))
            {
                try
                {
                    Ready(host, null);
                    host.Refresh();
                    IntPtr hwnd = host.MainWindowHandle;
                    RequireForeground(host, id, hwnd);
                    DesktopFrame frame = Desktop.Capture(hwnd, 420);
                    if (frame.ProcessId != host.Id || frame.Title != Title(id) || frame.Window != hwnd)
                        throw new Exception("Unexpected fixture identity.");
                    using (var stream = new MemoryStream(frame.Jpeg))
                    using (var picture = new Bitmap(stream))
                    {
                        var sample = picture.GetPixel(picture.Width / 2, picture.Height / 2);
                        if (picture.Width != frame.Width || picture.Height != frame.Height ||
                            Math.Max(frame.Width, frame.Height) != 420 || sample.B - sample.R < 50)
                            throw new Exception("Fixture JPEG dimensions or color incorrect.");
                    }

                    var input = new AgentAction { Kind = "type", Text = "ABC测试\U0001F331" };
                    var received = new StringBuilder();
                    Desktop.InputSink sink = delegate(Desktop.INPUT[] packets) {
                        if (packets.Length % 2 != 0) throw new Exception("Unpaired input.");
                        for (int i = 0; i < packets.Length; i += 2)
                        {
                            var down = packets[i].data.key;
                            var up = packets[i + 1].data.key;
                            if (packets[i].type != 1 || packets[i + 1].type != 1 ||
                                down.vk != 0 || up.vk != 0 || down.flags != 4 || up.flags != 6 ||
                                up.scan != down.scan) throw new Exception("Bad Unicode input packet.");
                            received.Append((char)down.scan);
                        }
                    };
                    RequireForeground(host, id, hwnd);
                    Desktop.Execute(frame, input, CancellationToken.None, sink);
                    if (received.ToString() != input.Text) throw new Exception("Wrong Unicode text.");

                    Ready(host, "change");
                    RequireForeground(host, id, hwnd);
                    bool stale = false;
                    try { Desktop.Execute(frame, input, CancellationToken.None, sink); }
                    catch (InvalidOperationException e) { stale = e.Message.Contains("已变化"); }
                    if (!stale || received.ToString() != input.Text) throw new Exception("Stale frame accepted.");

                    Ready(host, "button");
                    RequireForeground(host, id, hwnd);
                    var danger = Desktop.Capture(hwnd, 420);
                    var enter = new AgentAction { Kind = "key", Key = "enter" };
                    bool blocked = false;
                    try { Desktop.Execute(danger, enter, CancellationToken.None, sink); }
                    catch (InvalidOperationException e) { blocked = e.Message.Contains("敏感操作"); }
                    if (!blocked) throw new Exception("Dangerous button accepted.");

                    Ready(host, "password");
                    RequireForeground(host, id, hwnd);
                    try { Desktop.Capture(hwnd, 420); }
                    catch (InvalidOperationException e) { if (e.Message.Contains("密码框")) return; throw; }
                    throw new Exception("Password field was not blocked.");
                }
                finally
                {
                    host.StandardInput.Close();
                    host.WaitForExit(2000);
                }
            }
        }
    }
}

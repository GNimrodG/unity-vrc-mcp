// Optional watcher that closes one-button notices (EditorUtility.DisplayDialog with only "Ok") which freeze the editor
// until someone clicks them, e.g. VRCFury's "Mobile Sync" warning or an SDK build-hook error box. Windows only.
// It runs on a background thread because the dialog blocks Unity's main thread; the dialog's text goes to the Console.
// Dialogs with more than one button are real choices and are never touched. Off by default
// (Tools > Unity VRC MCP > Auto-close one-button dialogs, an EditorPrefs setting shared by all projects).

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace UnityVrcMcp.Editor
{
    [InitializeOnLoad]
    internal static class UnityVrcMcpDialogWatcher
    {
        internal const string PrefKey = "UnityVrcMcp.AutoCloseDialogs";
        const string MenuPath = "Tools/Unity VRC MCP/Auto-close one-button dialogs";
        const int PollMs = 500;
        const int MinOpenMs = 1000; // leave a notice up briefly so it isn't closed while it is still being created

        static volatile bool _enabled;
        static Thread _thread;
        static readonly int ProcessId = System.Diagnostics.Process.GetCurrentProcess().Id;
        static readonly Dictionary<IntPtr, DateTime> FirstSeen = new Dictionary<IntPtr, DateTime>();

        /// <summary>Recently closed notices (newest last), for unity_status.</summary>
        internal static readonly ConcurrentQueue<string> Closed = new ConcurrentQueue<string>();

        static UnityVrcMcpDialogWatcher()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor) return;
            _enabled = EditorPrefs.GetBool(PrefKey, false);
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            EditorApplication.quitting += Stop;
            if (_enabled) Start();
        }

        internal static bool Enabled
        {
            get => _enabled;
            set
            {
                EditorPrefs.SetBool(PrefKey, value);
                _enabled = value;
                if (value) Start();
            }
        }

        [MenuItem(MenuPath, false, 30)]
        static void Toggle() => Enabled = !Enabled;

        [MenuItem(MenuPath, true)]
        static bool ToggleValidate()
        {
            Menu.SetChecked(MenuPath, _enabled);
            return Application.platform == RuntimePlatform.WindowsEditor;
        }

        static void Start()
        {
            if (_thread != null && _thread.IsAlive) return;
            _thread = new Thread(Loop) { IsBackground = true, Name = "UnityVrcMcp dialog watcher" };
            _thread.Start();
        }

        static void Stop() => _enabled = false;

        static void Loop()
        {
            while (_enabled)
            {
                try { Scan(); }
                catch (Exception e) { Debug.LogWarning("[Unity VRC MCP] dialog watcher: " + e.Message); }
                Thread.Sleep(PollMs);
            }
        }

        static void Scan()
        {
            var seen = new HashSet<IntPtr>();
            EnumWindows((h, lParam) =>
            {
                if (!IsWindowVisible(h) || ClassOf(h) != "#32770") return true;
                GetWindowThreadProcessId(h, out var pid);
                if (pid != ProcessId) return true;
                seen.Add(h);
                if (!FirstSeen.TryGetValue(h, out var first)) FirstSeen[h] = first = DateTime.UtcNow;
                if ((DateTime.UtcNow - first).TotalMilliseconds < MinOpenMs) return true;

                var buttons = new List<IntPtr>();
                var text = new StringBuilder();
                var progress = false;
                EnumChildWindows(h, (c, childParam) =>
                {
                    if (!IsWindowVisible(c)) return true;
                    var cls = ClassOf(c);
                    if (cls == "Button") buttons.Add(c);
                    else if (cls == "msctls_progress32") progress = true;
                    else if (cls == "Static" || cls == "Edit" || cls == "RichEdit20W")
                    {
                        var t = TextOf(c).Trim();
                        if (t.Length > 0) text.AppendLine(t);
                    }

                    return true;
                }, IntPtr.Zero);

                // Only a notice: one Ok/Close button and no progress bar. Unity's busy and progress windows
                // ("Compiling Scripts (busy for 0:40)...") are #32770 dialogs with a single Cancel button too, and
                // pressing that cancels the compile or build. More buttons means a real choice for the user.
                if (buttons.Count != 1 || progress) return true;
                var title = TextOf(h);
                var button = TextOf(buttons[0]).Replace("&", "").Trim();
                if (!IsAcknowledgeButton(button) || title.IndexOf("busy", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                PostMessage(h, WM_COMMAND, (IntPtr)(GetDlgCtrlID(buttons[0]) & 0xFFFF), buttons[0]);
                var line = $"{DateTime.Now:HH:mm:ss} \"{title}\": {text.ToString().Trim()}";
                Closed.Enqueue(line);
                TrimClosed();
                // Debug.Log is thread-safe; the entry shows once the main thread runs again. The text starts on the first
                // line because the Console list only shows that one.
                Debug.LogWarning($"[Unity VRC MCP] Closed \"{title}\" ({button}): {text.ToString().Trim()}\n(Turn this off: {MenuPath}.)");
                return true;
            }, IntPtr.Zero);

            foreach (var h in FirstSeen.Keys.Where(k => !seen.Contains(k)).ToList()) FirstSeen.Remove(h);
        }

        internal static bool IsAcknowledgeButton(string label) =>
            string.Equals(label, "OK", StringComparison.OrdinalIgnoreCase) || string.Equals(label, "Close", StringComparison.OrdinalIgnoreCase);

        static void TrimClosed()
        {
            while (Closed.Count > 10)
                if (!Closed.TryDequeue(out var _)) break;
        }

        // ---------- Win32 ----------

        delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

        const uint WM_GETTEXT = 0x000D, WM_GETTEXTLENGTH = 0x000E, WM_COMMAND = 0x0111, SMTO_ABORTIFHUNG = 0x0002;

        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumProc f, IntPtr l);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern int GetDlgCtrlID(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, StringBuilder l, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll")]
        static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);

        static string ClassOf(IntPtr h)
        {
            var sb = new StringBuilder(64);
            GetClassName(h, sb, sb.Capacity);
            return sb.ToString();
        }

        // WM_GETTEXT with a timeout: the dialog belongs to the main thread, which only answers while the dialog's loop runs
        static string TextOf(IntPtr h)
        {
            if (SendMessageTimeout(h, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 1000, out var len) == IntPtr.Zero) return "";
            var n = (int)len;
            if (n <= 0) return "";
            var sb = new StringBuilder(Math.Min(n, 65536) + 1);
            SendMessageTimeout(h, WM_GETTEXT, (IntPtr)sb.Capacity, sb, SMTO_ABORTIFHUNG, 1000, out _);
            return sb.ToString();
        }
    }
}

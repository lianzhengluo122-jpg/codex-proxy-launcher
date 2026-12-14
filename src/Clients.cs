using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace CodexProxy
{
    internal sealed class Clients
    {
        internal readonly string Desktop, Cli, Browser;
        internal string Profile;
        internal Process LoginBrowser;
        internal const string Switches =
            "--proxy-server=http://127.0.0.1:17897 --proxy-bypass-list=\"localhost;127.0.0.1\" --disable-quic";
        static string FindFile(params string[] files) { return files.FirstOrDefault(f => File.Exists(f)); }

        // Read the current user's registration, not the whole WindowsApps directory.
        static string Discover()
        {
            const string path = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
            using (var store = Registry.CurrentUser.OpenSubKey(path, false))
            {
                if (store == null) return null;
                var names = store.GetSubKeyNames().Where(n => Regex.IsMatch(n,
                    @"^OpenAI\.Codex_[0-9.]+_(x64|arm64|x86)__2p2nqsd0c76g0$", RegexOptions.IgnoreCase));
                foreach (string name in names.OrderByDescending(n => new Version(n.Split('_')[1])))
                using (var key = store.OpenSubKey(name, false))
                {
                    string root = key == null ? null : key.GetValue("PackageRootFolder") as string;
                    if (String.IsNullOrEmpty(root)) continue;
                    string app = FindFile(Path.Combine(root,@"app\ChatGPT.exe"),Path.Combine(root,@"app\Codex.exe"));
                    if (app != null) return app;
                }
            }
            return null;
        }

        internal Clients()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string x86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            Desktop = Discover() ?? FindFile(Path.Combine(local,@"Programs\Codex\Codex.exe"),
                Path.Combine(local,@"Codex\Codex.exe"),Path.Combine(pf,@"Codex\Codex.exe"));
            if (Desktop != null) Cli = FindFile(Path.Combine(Path.GetDirectoryName(Desktop),@"resources\codex.exe"));
            if (Cli == null)
            {
                foreach (string part in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
                {
                    string directory = part.Trim().Trim('"');
                    if (directory.Length < 3 || !Path.IsPathRooted(directory)) continue;
                    string candidate = Path.Combine(directory,"codex.exe");
                    if (File.Exists(candidate)) { Cli = candidate; break; }
                }
            }
            Browser = FindFile(Path.Combine(pf,@"Google\Chrome\Application\chrome.exe"),
                Path.Combine(x86,@"Google\Chrome\Application\chrome.exe"),
                Path.Combine(local,@"Google\Chrome\Application\chrome.exe"),
                Path.Combine(x86,@"Microsoft\Edge\Application\msedge.exe"),
                Path.Combine(pf,@"Microsoft\Edge\Application\msedge.exe"));
        }

        internal bool DesktopOpen()
        {
            if (Desktop == null) return false;
            int session;
            using (Process self = Process.GetCurrentProcess()) session = self.SessionId;
            foreach (Process p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Desktop)))
            using (p)
            {
                try
                {
                    if (p.SessionId == session &&
                        String.Equals(p.MainModule.FileName, Desktop, StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch (System.ComponentModel.Win32Exception) {} catch (InvalidOperationException) {}
            }
            return false;
        }

        internal static ProcessStartInfo Info(string path, string args, string dir)
        {
            var p = new ProcessStartInfo(path, args) { UseShellExecute=false, WorkingDirectory=dir };
            // This dictionary belongs only to the new process. No setx, registry write or shell.
            p.EnvironmentVariables["HTTP_PROXY"] = Engine.Proxy;
            p.EnvironmentVariables["HTTPS_PROXY"] = Engine.Proxy;
            p.EnvironmentVariables["NO_PROXY"] = "localhost,127.0.0.1,::1";
            p.EnvironmentVariables.Remove("ALL_PROXY");
            return p;
        }

        internal Process StartDesktop()
        {
            if (Desktop == null) throw new FileNotFoundException("未找到已安装的 Codex 桌面版。");
            if (DesktopOpen()) throw new InvalidOperationException("已有桌面版正在运行。请从托盘完全退出后再试。");
            return Process.Start(DesktopInfo());
        }
        internal ProcessStartInfo DesktopInfo()
        {
            var p = Info(Desktop,Switches,Path.GetDirectoryName(Desktop));
            p.EnvironmentVariables["WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS"] = "--proxy-server=" + Engine.Proxy;
            return p;
        }
        internal Process StartCli(string directory, bool login)
        {
            if (Cli == null) throw new FileNotFoundException("未找到 codex.exe。请安装 Codex 桌面版或将 CLI 加入 PATH。");
            return Process.Start(Info(Cli,login ? "login --device-auth" : "",directory));
        }

        internal Process StartLogin()
        {
            if (Browser == null) throw new FileNotFoundException("未找到 Chrome 或 Edge，无法创建隔离登录窗口。");
            if (Cli == null) throw new FileNotFoundException("未找到 Codex CLI，无法启动设备码登录。");
            Profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CodexProxyLogin",Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Profile);
            string flags = Switches + " --user-data-dir=\"" + Profile + "\"" +
                " --no-first-run --no-default-browser-check --disable-background-networking --disable-background-mode" +
                " --disable-sync --disable-component-update --force-webrtc-ip-handling-policy=disable_non_proxied_udp" +
                " --host-resolver-rules=\"MAP * ~NOTFOUND, EXCLUDE localhost, EXCLUDE 127.0.0.1, EXCLUDE [::1]\"" +
                (Path.GetFileName(Browser).Equals("msedge.exe",StringComparison.OrdinalIgnoreCase) ? " --inprivate" : " --incognito") +
                " --new-window https://auth.openai.com/codex/device";
            try
            {
                LoginBrowser = Process.Start(Info(Browser,flags,Path.GetDirectoryName(Browser)));
                return StartCli(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),true);
            }
            catch { EndLogin(); throw; }
        }

        internal void EndLogin()
        {
            bool canDelete = true;
            if (LoginBrowser != null)
            {
                try
                {
                    if (!LoginBrowser.HasExited) { LoginBrowser.CloseMainWindow(); canDelete = LoginBrowser.WaitForExit(1400); }
                }
                catch { canDelete = false; }
                LoginBrowser.Dispose(); LoginBrowser = null;
            }
            if (Profile == null) return;
            string root = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CodexProxyLogin"));
            try
            {
                string full = Path.GetFullPath(Profile);
                if (canDelete && String.Equals(Path.GetDirectoryName(full),root,StringComparison.OrdinalIgnoreCase) &&
                    Regex.IsMatch(Path.GetFileName(full), "^[0-9a-f]{32}$") && Directory.Exists(full) &&
                    (File.GetAttributes(full) & FileAttributes.ReparsePoint)==0)
                    Directory.Delete(full, true);
                if (Directory.Exists(full)) Engine.Log("登录窗口仍占用临时目录。关闭隔离窗口后可在 %LOCALAPPDATA%\\CodexProxyLogin 中清理。");
            }
            catch { Engine.Log("登录临时目录未完全清理。请关闭隔离窗口后检查 %LOCALAPPDATA%\\CodexProxyLogin。"); }
            Profile = null;
        }
    }
}

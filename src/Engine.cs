using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace CodexProxy
{
    internal sealed class Engine : IDisposable
    {
        public const int Port = 17897;
        internal string Expected { get; private set; }
        public const string Proxy = "http://127.0.0.1:17897";
        public const string Version = "v1.19.35";
        const string Url = "https://github.com/MetaCubeX/mihomo/releases/download/" + Version +
            "/mihomo-windows-amd64-compatible-" + Version + ".zip";
        const string ZipSha = "EF7DD4DFD66A3C0F89325B6A69A946CA0962F5419C2E35DF70D64647CDE5DC6A";
        const string ExeSha = "C9FD94DDD922BBF0151D046F3B3DB4F4BE02DA9F8BFC32CF288ACDE0CD507F27";
        internal static readonly string Root = Path.GetDirectoryName(typeof(Engine).Assembly.Location);
        internal static readonly string LogPath = Path.Combine(Root, "launcher.log");
        readonly string core = Path.Combine(Root, "core", "mihomo.exe");
        readonly string config = Path.Combine(Root, "codex-proxy.yaml");
        readonly object gate = new object();
        readonly Action<string> report;
        internal event Action<string,string,string> Traffic;
        static readonly Regex Forwarded = new Regex(
            @"\[TCP\]\s+.+?\s+-->\s+([a-z0-9._-]+):\d+\s+match\s+.+?\s+using\s+CODEX-PROXY\[Primary\]",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        internal static string ForwardHost(string line)
        {
            Match m = Forwarded.Match(line);
            return m.Success ? m.Groups[1].Value.TrimEnd('.').ToLowerInvariant() : "";
        }
        internal static bool Target(string host)
        {
            return host=="openai.com" || host=="chatgpt.com" ||
                host.EndsWith(".openai.com",StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(".chatgpt.com",StringComparison.OrdinalIgnoreCase);
        }
        void HandleLine(string line)
        {
            if (line.IndexOf("uuid",StringComparison.OrdinalIgnoreCase)>=0 ||
                line.IndexOf("short-id",StringComparison.OrdinalIgnoreCase)>=0 ||
                line.IndexOf("public-key",StringComparison.OrdinalIgnoreCase)>=0) return;
            int start = line.IndexOf("msg=\"",StringComparison.Ordinal);
            string body = start>=0 ? line.Substring(start+5).TrimEnd('"') : line;
            if (body.Length>600) body = body.Substring(0,600);
            string host = ForwardHost(body);
            string owner="";
            if (host.Length>0)
            {
                Match src=Regex.Match(body,@"\[TCP\]\s+127\.0\.0\.1:(\d+)");
                int port;
                if (src.Success && Int32.TryParse(src.Groups[1].Value,out port))
                    owner=PortTable.ClientPath(port);
            }
            Log("[Mihomo] " + body + (owner.Length==0 ? "" : "  ["+Path.GetFileName(owner)+"]"));
            var callback = Traffic;
            if (callback!=null && (host.Length>0 || body.Contains("[TCP]") || body.Contains("[UDP]")))
                callback(host,body,owner);
        }
        volatile bool closed;
        CoreJob job;
        internal Engine(Action<string> status) { report = status; }
        internal bool Running
        {
            get { lock(gate) return job != null && job.Alive && PortTable.Owner(true, true) == job.Pid; }
        }
        internal int Pid { get { lock(gate) return job == null ? -1 : job.Pid; } }
        static readonly object logGate = new object();
        internal static void Log(string msg)
        {
            lock(logGate)
            {
                try
                {
                    if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 256*1024)
                        File.WriteAllText(LogPath, "", Encoding.UTF8);
                    File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " +
                        msg.Replace("\r"," ").Replace("\n"," ") + Environment.NewLine, Encoding.UTF8);
                }
                catch (IOException) {} catch (UnauthorizedAccessException) {}
            }
        }
        void Say(string msg) { Log(msg); if (report != null) report(msg); }
        static string Hash(Stream data)
        {
            using (SHA256 sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "");
        }
        static bool Good(string path, string hash)
        {
            using (Stream s = File.OpenRead(path)) return Hash(s) == hash;
        }
        static void CopyBounded(Stream from, Stream to, int limit)
        {
            byte[] buffer = new byte[81920];
            int read;
            while ((read = from.Read(buffer,0,buffer.Length)) > 0)
            {
                if ((limit -= read) < 0) throw new InvalidDataException("内核包大小异常。");
                to.Write(buffer,0,read);
            }
        }
        void Fetch()
        {
            Say("正在从 GitHub 下载 Mihomo " + Version + "…");
            string dir = Path.GetDirectoryName(core);
            Directory.CreateDirectory(dir);
            string tmp = Path.Combine(dir, Guid.NewGuid().ToString("N"));
            string zip = tmp + ".zip";
            try
            {
                // The download is not sent through the user's node. No machine settings are written.
                var req = (HttpWebRequest)WebRequest.Create(Url);
                req.Proxy = null;
                req.UserAgent = "CodexProxyLauncher/1.0";
                req.Timeout = 45000;
                req.ReadWriteTimeout = 45000;
                using (var res = (HttpWebResponse)req.GetResponse())
                using (var stream = res.GetResponseStream())
                using (var file = new FileStream(zip, FileMode.CreateNew, FileAccess.Write))
                {
                    if (res.ResponseUri.Scheme != "https") throw new InvalidDataException("下载地址不是 HTTPS。");
                    CopyBounded(stream, file, 40000000);
                }
                if (!Good(zip,ZipSha)) throw new InvalidDataException("官方压缩包 SHA-256 不匹配，已停止。");
                using (var archive = ZipFile.OpenRead(zip))
                {
                    var entry = archive.GetEntry("mihomo-windows-amd64-compatible.exe");
                    if (entry == null) throw new InvalidDataException("压缩包中未找到预期的内核文件。");
                    using (var s = entry.Open())
                    using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
                        CopyBounded(s, f, 95000000);
                }
                if (!Good(tmp,ExeSha)) throw new InvalidDataException("内核 SHA-256 不匹配，已停止。");
                File.Move(tmp, core);
            }
            catch (WebException e)
            {
                throw new IOException("GitHub 下载失败（" + e.Status + "）。请重试，或按使用说明手动放入官方内核。");
            }
            finally { TryDelete(tmp); TryDelete(zip); }
        }
        static void TryDelete(string file) { try { File.Delete(file); } catch {} }

        string Args { get { return "-d \"" + Root + "\" -f \"" + config + "\""; } }

        static ProcessStartInfo Hidden(string exe, string args)
        {
            return new ProcessStartInfo(exe, args) {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Root,
                RedirectStandardError = true, RedirectStandardOutput = true
            };
        }
        static string Capture(ProcessStartInfo start, int timeout, string label)
        {
            using (Process p = Process.Start(start))
            {
                var stdout = p.StandardOutput.ReadToEndAsync();
                var stderr = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(timeout))
                {
                    try { p.Kill(); p.WaitForExit(1000); } catch {}
                    throw new TimeoutException(label + "超时，已取消。");
                }
                string output = stdout.Result.Trim();
                string err = stderr.Result.Trim();
                if (p.ExitCode != 0)
                {
                    if (label == "出口核验")
                    {
                        string detail = err.Length > 160 ? err.Substring(0,160) : err;
                        throw new IOException("出口核验失败（curl " + p.ExitCode + "）。" + detail);
                    }
                    throw new IOException("Mihomo 配置检查失败，退出码 " + p.ExitCode + "。请核对节点参数。");
                }
                return output;
            }
        }
        void WaitReady()
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 10000)
            {
                lock(gate)
                {
                    if (closed || job == null) throw new OperationCanceledException();
                    if (!job.Alive) throw new IOException("Mihomo 提前退出，请检查端口冲突、配置及目录写入权限。");
                }
                if (Running)
                {
                    try
                    {
                        using (var client = new TcpClient(AddressFamily.InterNetwork))
                        {
                            var ar = client.BeginConnect(IPAddress.Loopback, Port, null, null);
                            using (var wait = ar.AsyncWaitHandle)
                                if (wait.WaitOne(400)) { client.EndConnect(ar); if (Running) return; }
                        }
                    }
                    catch (SocketException) {}
                }
                Thread.Sleep(100);
            }
            throw new TimeoutException("等待 127.0.0.1:17897 超过 10 秒。未检测到本次内核的可用监听端口，已停止。");
        }
        internal void Verify()
        {
            if (!Running) throw new IOException("本次内核已退出或端口归属变化，请重新检测。");
            Say("正在通过本机代理核验出口 IP…");
            string curl = Path.Combine(Environment.SystemDirectory,"curl.exe");
            if (!File.Exists(curl)) throw new FileNotFoundException("未找到 Windows 自带的 curl.exe。");
            var info = Hidden(curl, "-q -fsS --noproxy \"\" -x " + Proxy +
                " --connect-timeout 8 --max-time 16 --max-filesize 128 https://api.ipify.org");
            string ip = Capture(info,19000,"出口核验");
            IPAddress parsed;
            if (ip != Expected)
                throw new IOException("出口不符，期望 " + Expected + "，实际为 " +
                    (IPAddress.TryParse(ip, out parsed) ? parsed.ToString() : "无效响应") + "。已阻止启动。");
            if (!Running) throw new IOException("核验期间端口归属改变，已阻止启动。");
            Say("出口已核验  " + ip);
        }
        internal void Start()
        {
            try
            {
                if (closed) throw new OperationCanceledException();
                if (Running) { Verify(); return; }
                Stop();
                Say("正在检查端口与配置…");
                PortTable.RequireFree();
                if (!File.Exists(config)) throw new FileNotFoundException("请将 codex-proxy.example.yaml 复制为 codex-proxy.yaml 并填写节点参数。请勿单独移动 EXE。");
                using (var configLock = File.OpenRead(config))
                {
                    Expected = NodeConfig.Parse(File.ReadAllText(config, Encoding.UTF8));
                    if (!File.Exists(core)) Fetch();
                    Say("正在验证官方内核与节点配置…");
                    using (var exeLock = File.OpenRead(core))
                    {
                        if (Hash(exeLock) != ExeSha)
                            throw new InvalidDataException("mihomo.exe 校验失败，未运行。请移走该文件，再点重新检测下载官方内核。");
                        Capture(Hidden(core,"-t " + Args),12000,"检查配置");
                        PortTable.RequireFree();
                        lock(gate)
                        {
                            if (closed) throw new OperationCanceledException();
                            job = new CoreJob(core,Args,Root,HandleLine);
                        }
                        Say("正在等待 127.0.0.1:17897 就绪…");
                        WaitReady();
                    }
                }
                Log("Mihomo " + Version + " 已就绪，PID " + Pid);
                Verify();
            }
            catch { Stop(); throw; }
        }
        internal void Stop()
        {
            lock(gate)
            {
                if (job == null) return;
                int pid = job.Pid;
                job.Dispose(); job = null;
                Log("已结束本次 Mihomo，PID " + pid);
            }
        }
        public void Dispose() { closed = true; Stop(); }
    }
}

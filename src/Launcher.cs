using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Path = System.IO.Path;

[assembly: AssemblyTitle("Codex 局部代理")]
[assembly: AssemblyDescription("Codex desktop and CLI local proxy launcher")]
[assembly: AssemblyProduct("CodexProxy")]
[assembly: AssemblyVersion("1.0.0.0")]

namespace CodexProxy
{
    internal sealed class Launcher
    {
        readonly Window window;
        readonly Engine engine;
        readonly Clients clients;
        readonly DispatcherTimer timer;
        readonly TextBox lines;
        readonly Button desk,cli,login,check,stop;
        Process session;
        bool busy, ready, waiting, closing, observed;
        int absent, ticks;
        string mode="", lastHost="", lastTime="";
        T Get<T>(string name) where T:FrameworkElement { return (T)window.FindName(name); }
        TextBlock Text(string name) { return Get<TextBlock>(name); }
        static SolidColorBrush BrushOf(string value) { return (SolidColorBrush)new BrushConverter().ConvertFromString(value); }

        [STAThread]
        static int Main(string[] args)
        {
            bool test = Array.IndexOf(args, "--check") >= 0;
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            bool owner;
            using (Mutex mutex = new Mutex(true,@"Local\CodexProxyLauncher_17897_FAC10B",out owner))
            {
                if (!owner)
                {
                    if (!test) MessageBox.Show("启动器已经在运行。请切回原窗口。","Codex 局部代理");
                    return 2;
                }
                try
                {
                    Engine.Log("—— 新的启动器会话 ——");
                    if (test)
                    {
                        using (var engine=new Engine(null)) engine.Start();
                        return 0;
                    }
                    var app = new Application { ShutdownMode=ShutdownMode.OnMainWindowClose };
                    var ui = new Launcher(Array.IndexOf(args,"--desktop")>=0);
                    try { app.Run(ui.window); }
                    finally { ui.Cleanup(); }
                    return 0;
                }
                catch (Exception e)
                {
                    Engine.Log("启动失败  " + e.GetBaseException().Message);
                    if (!test) MessageBox.Show(e.GetBaseException().Message,"启动失败",MessageBoxButton.OK,MessageBoxImage.Error);
                    return 1;
                }
                finally { mutex.ReleaseMutex(); }
            }
        }
        internal static Window ReadWindow()
        {
            using (Stream xaml=Assembly.GetExecutingAssembly().GetManifestResourceStream("Window.xaml"))
            {
                var w = (Window)XamlReader.Load(xaml);
                w.Icon = (ImageSource)w.Resources["AppIcon"];
                w.MaxHeight = SystemParameters.WorkArea.Height - 8;
                return w;
            }
        }
        internal Launcher(bool auto)
        {
            window=ReadWindow();
            clients=new Clients();
            engine=new Engine(Progress);
            engine.Traffic+=Traffic;
            lines=Get<TextBox>("Lines");
            desk=Get<Button>("Desk"); cli=Get<Button>("Cli"); login=Get<Button>("Login");
            check=Get<Button>("Recheck"); stop=Get<Button>("Stop");
            timer=new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(900) };
            timer.Tick+=(s,e)=>{ try { Tick(); } catch(Exception ex) { Fail(ex); } };
            desk.Click+=(s,e)=>RequestDesktop();
            cli.Click+=(s,e)=>RequestCli();
            login.Click+=(s,e)=>RequestLogin();
            check.Click+=async (s,e)=>await Prepare("","");
            stop.Click+=(s,e)=>{
                if (session!=null && !Confirm("停止后，当前 Codex 仍会指向已关闭的本地端口。建议先退出 Codex。现在停止代理吗？")) return;
                Finish("本次代理已停止","要再次使用，请点击「重新检测」。");
            };
            Get<Button>("ShowLog").Click+=(s,e)=>OpenText(Engine.LogPath);
            Get<Button>("ResetView").Click+=(s,e)=>{
                lines.Clear();
                if (session==null || mode=="login") return;
                observed=false;
                ticks=0;
                Badge("待验证流量","#735212","#F9EDCC");
                Show("等待新的目标连接","请在 Codex 里发一条消息。若复用已有连接，Mihomo 可能不会新增连接日志。");
            };
            Get<Button>("Help").Click+=(s,e)=>OpenText(Path.Combine(Engine.Root,"README.md"));
            window.Closing+=(s,e)=>Cleanup();
            window.Loaded+=async (s,e)=>{
                timer.Start();
                await Prepare("","");
                if (auto && ready && !closing) RequestDesktop();
            };
        }

        void OpenText(string file)
        {
            try
            {
                Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"notepad.exe"),
                    "\"" + file + "\"") { UseShellExecute=false });
            }
            catch (Exception ex) { MessageBox.Show(window,ex.Message,"打开文件失败"); }
        }
        bool Confirm(string body)
        {
            return MessageBox.Show(window,body,window.Title,MessageBoxButton.YesNo,
                MessageBoxImage.Information,MessageBoxResult.No)==MessageBoxResult.Yes;
        }
        void Badge(string msg,string fg,string bg)
        {
            Text("Badge").Text=msg;
            Text("Badge").Foreground=Get<Ellipse>("Dot").Fill=BrushOf(fg);
            Get<Border>("Pill").Background=BrushOf(bg);
        }
        void Show(string title,string detail)
        {
            Text("Headline").Text=title;
            Text("Detail").Text=detail;
        }
        void Buttons()
        {
            bool idle=!busy && !waiting && session==null;
            desk.IsEnabled=cli.IsEnabled=login.IsEnabled=ready && idle;
            if (waiting) desk.Content="等待旧进程退出…";
            else if (session!=null) desk.Content=mode=="desktop" ? "桌面版运行中" : "启动桌面版";
            cli.Content=session!=null && mode=="cli" ? "命令行运行中" : "启动命令行";
            login.Content=session!=null && mode=="login" ? "登录中" : "隔离登录";
            check.IsEnabled=idle;
            stop.IsEnabled=!busy && (ready || waiting || session!=null);
            stop.Content=waiting ? "取消等待并停止" : "停止代理";
        }
        void Progress(string msg)
        {
            if (closing) return;
            window.Dispatcher.BeginInvoke(new Action(delegate {
                if (!closing && busy) Text("Detail").Text=msg;
            }));
        }
        void Traffic(string host,string raw,string owner)
        {
            if (closing) return;
            string time=DateTime.Now.ToString("HH:mm:ss");
            window.Dispatcher.BeginInvoke(new Action(delegate {
                if (closing) return;
                string who=String.IsNullOrEmpty(owner) ? "" : Path.GetFileName(owner)+"  ";
                string entry=time+"  "+(host!="" ? who+host+"  →  CODEX-PROXY" : raw);
                if (lines.Text.Length>5000) lines.Text=lines.Text.Substring(lines.Text.Length-3000);
                if (lines.Text.Length>0) lines.AppendText(Environment.NewLine);
                lines.AppendText(entry);
                lines.ScrollToEnd();
                if (session==null || mode=="login" || !Engine.Target(host)) return;
                bool fromCodex=owner.Length>0 &&
                    (String.Equals(owner,clients.Cli,StringComparison.OrdinalIgnoreCase) ||
                     (mode=="desktop" && String.Equals(owner,clients.Desktop,StringComparison.OrdinalIgnoreCase)));
                if (!fromCodex)
                {
                    if (!observed) Show("已看到目标域名，来源待核实","连接已通过 CODEX-PROXY，但无法确认来自本次 Codex。请检查完整日志。");
                    return;
                }
                observed=true; lastHost=host; lastTime=time;
                Badge("已见目标流量","#066450","#DBF2EA");
                Show("已看到 Codex 连接目标域名",time+"  "+who+host+"  →  CODEX-PROXY。日志反映连接路径，不包含消息内容。");
            }));
        }

        async Task Prepare(string next,string directory)
        {
            if (closing || busy || session!=null) return;
            waiting=false; busy=true; ready=false; observed=false; absent=0; ticks=0;
            lines.Clear(); Text("Ip").Text="—"; Text("Connections").Text="核验中";
            Badge("检测中","#2F557E","#E3EBF7");
            Show("正在核验代理","正在检查端口、内核与出口地址…");
            Buttons();
            try
            {
                await Task.Run((Action)engine.Start);
                if (closing) return;
                if (!engine.Running) throw new IOException("代理已退出，请重新检测。");
                ready=true;
                Text("Ip").Text=engine.Expected;
                Badge("出口已核验","#076759","#DCF2EC");
                if (next=="")
                {
                    bool old=clients.DesktopOpen();
                    desk.Content=old?"等待退出并启动":"启动桌面版";
                    if (old) Show("检测到正在运行的桌面版","点击「等待退出并启动」，再从系统托盘彻底退出旧窗口。启动器会等待旧进程结束，并重新核验出口。");
                    else Show("出口正确，等待启动 Codex","启动后发一条消息。下方日志出现 OpenAI 或 ChatGPT 目标域名经 CODEX-PROXY 转发，才是目标流量证据。");
                    return;
                }
                if (next=="desktop" && clients.DesktopOpen()) { WaitDesktop(); return; }
                mode=next;
                if (next=="desktop") session=clients.StartDesktop();
                else if (next=="cli") session=clients.StartCli(directory,false);
                else session=clients.StartLogin();
                if (session==null) throw new InvalidOperationException("无法取得新启动的进程，请重试。");
                Engine.Log("会话启动  " + mode + "  PID " + session.Id);
                if (next=="login")
                {
                    Badge("隔离登录中","#265480","#DEEBF9");
                    Show("请在隔离窗口中输入设备码","查看新终端显示的一次性代码，确认网址为 auth.openai.com。请勿向他人透露设备码。");
                }
                else
                {
                    Badge("待验证流量","#735212","#F9EDCC");
                    Show("等待 Codex 发起连接","请在新启动的 Codex 中发一条测试消息。此窗口要保持运行，可以最小化。");
                }
            }
            catch (Exception ex) { if (!closing) Fail(ex); }
            finally { busy=false; if (!closing) Buttons(); }
        }
        void WaitDesktop()
        {
            waiting=true; absent=0;
            Badge("等待退出","#785514","#F9EDCC");
            Show("等待旧桌面版完全退出","请先保存工作，再从系统托盘选择「退出」。检测到旧进程结束后，将自动核验出口并启动新桌面版。");
            Engine.Log("发现同一安装目录的桌面版，等待用户退出。未结束旧进程。");
            Buttons();
        }
        async void RequestDesktop()
        {
            try
            {
                if (clients.DesktopOpen()) { WaitDesktop(); return; }
                await Prepare("desktop","");
            }
            catch (Exception e) { Fail(e); }
        }
        async void RequestCli()
        {
            using (var dialog=new Forms.FolderBrowserDialog {
                Description="选择 Codex CLI 的项目工作目录", ShowNewFolderButton=true,
                SelectedPath=Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) })
            {
                if (dialog.ShowDialog()==Forms.DialogResult.OK) await Prepare("cli",dialog.SelectedPath);
            }
        }
        async void RequestLogin()
        {
            if (!Confirm("这会打开独立的 Chrome 或 Edge，并运行 codex login --device-auth。仅在需要登录自己的账号时继续。设备码登录需已在账号或工作区中启用。继续吗？")) return;
            await Prepare("login","");
        }
        void Tick()
        {
            if (closing || busy || !ready) return;
            if (!engine.Running) { Fail(new IOException("代理内核已退出或本地端口归属已改变。请退出本次 Codex，再重新检测。")); return; }
            int count=PortTable.CountLocalClients();
            Text("Connections").Text=count<0?"本机回环":"当前连接  "+count;
            if (waiting)
            {
                if (clients.DesktopOpen()) absent=0;
                else if (++absent>=2) RequestDesktop();
                return;
            }
            if (session==null) return;
            ticks++;
            if (session.HasExited)
            {
                if (mode=="desktop" && clients.DesktopOpen()) { absent=0; return; }
                if (mode=="desktop" && ++absent<2) return;
                if (mode=="login")
                {
                    bool ok=session.ExitCode==0;
                    Finish(ok?"设备码登录已结束":"登录未完成",ok?"点击「重新检测」后可启动 Codex。":"请检查设备码登录权限，或确认是否已登录。");
                }
                else
                {
                    Finish("Codex 已退出，代理已停止",observed?"最近一次目标连接  "+lastTime+"  "+lastHost+"  →  CODEX-PROXY。":"本次未记录到目标域名转发。点击「查看日志」排查。");
                }
                return;
            }
            if (mode!="login" && ticks==40 && !observed)
                Show("尚未观察到目标域名转发","请在新窗口发消息后检查日志。仅有 api.ipify.org 说明出口检测通过。启动器不会自动开启 TUN。");
        }
        void ClearSession()
        {
            if (session!=null)
            {
                if (mode=="login")
                {
                    try { if (!session.HasExited) session.Kill(); } catch {}
                }
                session.Dispose(); session=null;
            }
            clients.EndLogin();
            waiting=false; ready=false; mode="";
        }
        void Finish(string title,string detail)
        {
            engine.Stop(); ClearSession();
            Text("Ip").Text="—"; Text("Connections").Text="已断开";
            Badge("已停止","#536471","#E3EAED"); Show(title,detail);
            desk.Content="启动桌面版"; Buttons();
        }
        void Fail(Exception ex)
        {
            string msg=ex.GetBaseException().Message;
            Engine.Log("失败  "+msg);
            Finish("未能启动或维持代理",msg);
            Badge("需处理","#A23226","#FBE5DF");
        }
        void Cleanup()
        {
            if (closing) return;
            closing=true; timer.Stop(); engine.Dispose(); ClearSession();
        }
    }
}

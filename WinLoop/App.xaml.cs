using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Diagnostics;
using System.Text;
using WinLoop.Models;
// using System.Windows.Forms; (fully-qualify WinForms types to avoid conflicts with WPF)

namespace WinLoop
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        private static string _logFilePath;
        private static App _instance;
        private System.Windows.Forms.NotifyIcon _notifyIcon;
        private SystemIntegration.MouseHookService _mouseHookService;
        private SystemIntegration.WindowManagementService _windowManagementService;
        private UI.MenuOverlayWindow _menuOverlayWindow;
        private SystemIntegration.KeyboardHookService _keyboardHookService;
        private UI.XuanKongSiOverlayWindow _xuanKongSiOverlayWindow;
        private XuanKongSiConfig _xuanKongSiConfig;

        // ---------- 日志：单写入器 + 缓冲 + 轮转 ----------
        // 旧实现每次 Log 都 new StreamWriter 做一遍完整的开/关文件，且没有任何同步：
        //   · 钩子线程每秒可能写十几次 → 全部变成系统级鼠标延迟；
        //   · UI 线程与钩子线程同时写 → 后到的那个抛 IOException 被吞掉，日志静默丢失。
        private static readonly object _logLock = new object();
        private static StreamWriter _logWriter;
        private static long _logBytes;
        private const long LogMaxBytes = 2 * 1024 * 1024;

        // ---------- 鼠标移动合并 ----------
        // 高回报率鼠标（1000~8000Hz）按住中键时，钩子每秒能推送上千次移动。
        // 每次一个 BeginInvoke 会把 UI 队列打满，所以最多只保留一个在途更新。
        private long _lastMovePacked;      // x 在高 32 位、y 在低 32 位，整体原子发布
        private int _movePending;

        // ---------- 窗口动作串行闸门 ----------
        // 动作已移到线程池执行，但仍保证同一时刻只跑一个，避免两次快速手势互相踩。
        private readonly SemaphoreSlim _actionGate = new SemaphoreSlim(1, 1);

        /// <summary>
        /// 设置窗口的单例引用。托盘双击连点、右键菜单反复点「打开设置」都走
        /// <see cref="ShowSettingsWindow"/>，全程只允许存在一个设置窗口 ——
        /// 以前每次触发都 new 一个，连点几下就开出一排窗口。
        /// </summary>
        private static UI.SettingsWindow _settingsWindow;

        /// <summary>
        /// 显示设置窗口；已存在就前置，不重复创建。
        /// <para>
        /// 判活用 `IsLoaded` 而不是 `!= null`：窗口被 Close 之后引用还在
        /// （Closed 事件里才清），但 IsLoaded 已经变回 false，直接 Activate
        /// 一个已关闭的窗口会抛 InvalidOperationException。
        /// </para>
        /// <para>
        /// `Topmost` 一开一关是为了把窗口顶到最前 —— 单纯 Activate 在后台进程里
        /// 有时只是任务栏闪烁不真正前置（Windows 的前台锁机制）。
        /// </para>
        /// </summary>
        private static void ShowSettingsWindow()
        {
            try
            {
                var win = _settingsWindow;
                if (win != null && win.IsLoaded)
                {
                    if (win.WindowState == WindowState.Minimized)
                    {
                        win.WindowState = WindowState.Normal;
                    }
                    win.Activate();
                    win.Topmost = true;
                    win.Topmost = false;
                    return;
                }

                win = new UI.SettingsWindow();
                _settingsWindow = win;
                win.Closed += (s, e) =>
                {
                    if (ReferenceEquals(_settingsWindow, s)) _settingsWindow = null;
                };
                win.Show();
                win.Activate();
            }
            catch (Exception ex)
            {
                Log("Show settings error: " + ex.Message);
            }
        }
        
        /// <summary>
        /// 更新鼠标钩子服务的触发时长
        /// </summary>
        public static void UpdateTriggerDelay(int delayMs)
        {
            if (_instance?._mouseHookService != null)
            {
                _instance._mouseHookService.TriggerDelayMs = delayMs;
                Log($"TriggerDelayMs updated to {delayMs}");
            }
        }

        public static void UpdateXuanKongSi(XuanKongSiConfig config)
        {
            if (_instance == null) return;

            _instance._xuanKongSiConfig = config ?? new XuanKongSiConfig();

            if (_instance._keyboardHookService != null)
            {
                _instance._keyboardHookService.HoldDelayMs = _instance._xuanKongSiConfig.HoldDurationMs;
                _instance._keyboardHookService.TargetKey = _instance._xuanKongSiConfig.TriggerKey;
            }

            Log($"XuanKongSi updated: enabled={_instance._xuanKongSiConfig.Enabled}, trigger={_instance._xuanKongSiConfig.TriggerKey}, hold={_instance._xuanKongSiConfig.HoldDurationMs}ms, content={_instance._xuanKongSiConfig.ContentType}");
        }

        /// <summary>
        /// 更新「系统分屏修饰键」（设置页保存后实时推送，与 UpdateTriggerDelay 同模式）。
        /// </summary>
        public static void UpdateSystemSnapModifier(Models.SnapModifierKey key)
        {
            if (_instance?._windowManagementService != null)
            {
                _instance._windowManagementService.SystemSnapModifierKey = key;
                Log($"SystemSnapModifier updated to {key}");
            }
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            _instance = this;

            // ---------- 字体自检开关 ----------
            // 内嵌字体的 pack URI 是否生效，**只能在真实入口程序集里验证**：
            // pack://application:,,, 的解析基准是入口程序集，用外部探针程序
            // 去引 WinLoop.dll 里的资源永远解析不到（会静默回退到 Arial），
            // 那是探针的问题、不是字体的问题。所以这个自检必须挂在 WinLoop.exe 上。
            //
            // 用法： WinLoop.exe --fontcheck [日志输出路径]
            // 输出： 在控制台与日志里打印字体的实际解析结果。
            if (e.Args != null && e.Args.Length > 0
                && string.Equals(e.Args[0], "--fontcheck", StringComparison.OrdinalIgnoreCase))
            {
                string outPath = e.Args.Length > 1 ? e.Args[1] : null;
                UI.FontSelfCheck.Run(outPath);
                Shutdown(0);
                return;
            }

            // ---------- 设置窗口自检开关 ----------
            // 构造设置窗口、遍历四个页面并逐页截图，全部完成后自动退出。
            // 用途：验证 XAML 在**运行时**能否正常解析。
            // 这类问题编译期查不出来 —— 例如把 TargetType="CheckBox" 的样式
            // 套到 RadioButton 上，编译通过，但一开窗就抛
            // "设置属性 System.Windows.FrameworkElement.Style 时引发了异常"。
            //
            // 用法： WinLoop.exe --settingscheck [输出目录]
            if (e.Args != null && e.Args.Length > 0
                && string.Equals(e.Args[0], "--settingscheck", StringComparison.OrdinalIgnoreCase))
            {
                string dir = e.Args.Length > 1 ? e.Args[1] : null;
                UI.SettingsSelfCheck.Run(dir);
                Shutdown(0);
                return;
            }

            // 标记处于启动阶段，SettingsWindow 在此阶段应被抑制（以避免启动时自动弹出）
            try
            {
                if (Application.Current != null)
                {
                    Application.Current.Properties["SuppressSettingsOnStartup"] = true;
                    Log("Set SuppressSettingsOnStartup = true");
                }
            }
            catch { }
            // 检查是否已有相同进程在运行（排除当前进程），若存在提示用户关闭或重试
            try
            {
                var cur = Process.GetCurrentProcess();
                while (true)
                {
                    var others = Process.GetProcessesByName(cur.ProcessName).Where(p => p.Id != cur.Id).ToArray();
                    if (others.Length == 0) break;

                    var sb = new StringBuilder();
                    foreach (var p in others)
                    {
                        try { sb.AppendLine($"PID {p.Id} - Started: {p.StartTime}"); } catch { sb.AppendLine($"PID {p.Id}"); }
                    }
                    // 记录检测到的已有实例，以便在无交互环境也能观测到该事件
                    Log("Existing instance(s) detected:\n" + sb.ToString());

                        var msg = $"检测到另一个 WinLoop 进程正在运行:\n{sb}\n请先关闭原有进程后再运行。\n(点击 [确定] 重新检测 或 [取消] 退出应用)";
                        var r = MessageBox.Show(msg, "WinLoop 已在运行", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
                        if (r == MessageBoxResult.OK)
                    {
                        // 等待一会再重试
                        System.Threading.Thread.Sleep(800);
                        continue;
                    }
                    else
                    {
                        // 退出应用
                        Shutdown();
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                // 如果检测过程出错，记录日志并继续启动
                Log("Process check error: " + ex.Message);
            }
            
            // 设置日志文件路径
            _logFilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinLoop", "log.txt");
            
            // 确保日志目录存在
            Directory.CreateDirectory(Path.GetDirectoryName(_logFilePath));
            
            // 写入启动日志
            Log("Application starting...");
            
            // 添加全局异常处理
            this.DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnCurrentDomainUnhandledException;

            try
            {
                // 创建托盘图标（从嵌入资源加载）
                _notifyIcon = new System.Windows.Forms.NotifyIcon();
                
                // 尝试从嵌入资源加载图标
                try
                {
                    var resourceStream = Application.GetResourceStream(new Uri("pack://application:,,,/Resources/trayIcon.ico"));
                    if (resourceStream != null)
                    {
                        _notifyIcon.Icon = new System.Drawing.Icon(resourceStream.Stream);
                    }
                    else
                    {
                        _notifyIcon.Icon = System.Drawing.SystemIcons.Application;
                    }
                }
                catch
                {
                    _notifyIcon.Icon = System.Drawing.SystemIcons.Application;
                }
                _notifyIcon.Text = "WinLoop";

                // 添加右键菜单
                var cms = new System.Windows.Forms.ContextMenuStrip();
                var openItem = new System.Windows.Forms.ToolStripMenuItem("打开设置");
                openItem.Click += (s, args) =>
                {
                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        try
                        {
                            ShowSettingsWindow();
                        }
                        catch (Exception ex)
                        {
                            Log("Tray open settings error: " + ex.Message);
                        }
                    });
                };
                var exitItem = new System.Windows.Forms.ToolStripMenuItem("退出");
                exitItem.Click += (s, args) =>
                {
                    _notifyIcon.Visible = false;
                    _notifyIcon.Dispose();
                    Application.Current.Dispatcher.Invoke(() => Application.Current.Shutdown());
                };
                cms.Items.Add(openItem);
                cms.Items.Add(new System.Windows.Forms.ToolStripSeparator());
                cms.Items.Add(exitItem);
                _notifyIcon.ContextMenuStrip = cms;

                _notifyIcon.Visible = true;
                _notifyIcon.DoubleClick += (s, args) =>
                {
                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        try
                        {
                            ShowSettingsWindow();
                        }
                        catch (Exception ex)
                        {
                            Log("Tray double-click error: " + ex.Message);
                        }
                    });
                };
            }
            catch (Exception ex)
            {
                Log("Tray init error: " + ex.Message);
            }

            // 初始化核心服务
            try
            {
                _windowManagementService = new SystemIntegration.WindowManagementService();
                _mouseHookService = new SystemIntegration.MouseHookService();
                _keyboardHookService = new SystemIntegration.KeyboardHookService();
                
                // 加载配置获取触发时长
                var configMgr = new Config.ConfigManager();
                var config = configMgr.LoadConfig();
                // 系统分屏修饰键要在拿到 config 之后才能推（服务先构造、再注入配置）
                _windowManagementService.SystemSnapModifierKey = config.SystemSnapModifier;
                _mouseHookService.TriggerDelayMs = config.TriggerDelay;
                _mouseHookService.SuppressMiddleClick = config.SuppressMiddleClick;
                _xuanKongSiConfig = config.XuanKongSi ?? new XuanKongSiConfig();
                config.XuanKongSi = _xuanKongSiConfig;
                _keyboardHookService.HoldDelayMs = _xuanKongSiConfig.HoldDurationMs;
                _keyboardHookService.TargetKey = _xuanKongSiConfig.TriggerKey;

                // 应用自启动设置
                SystemIntegration.AutoStartManager.ApplyAutoStartSetting(config.AutoStart);
                Log($"Auto-start setting applied: {config.AutoStart}");

                // 高亮判定的诊断日志开关（默认为关，见 DiagnosticHighlightLogging）
                InitDiagnosticFlag();

                // 订阅事件
                _mouseHookService.MiddleButtonTriggered += OnMiddleButtonTriggered;
                _mouseHookService.MiddleButtonReleased += OnMiddleButtonReleased;
                _mouseHookService.MouseMoved += OnGlobalMouseMoved;
                _mouseHookService.LeftButtonDown += OnGlobalLeftButtonDown;
                _keyboardHookService.HotkeyTriggered += OnXuanKongSiTriggered;
                _keyboardHookService.EscapePressed += OnXuanKongSiEscape;

                // 启动鼠标钩子
                _mouseHookService.Start();
                _keyboardHookService.Start();
                Log("Core services initialized and mouse hook started");
                
                // 启动完成后，允许设置窗口正常显示
                if (Application.Current != null)
                {
                    Application.Current.Properties["SuppressSettingsOnStartup"] = false;
                    Log("Set SuppressSettingsOnStartup = false (startup complete)");
                }
            }
            catch (Exception ex)
            {
                Log($"Core services init error: {ex.Message}");
            }
        }

        private void OnMiddleButtonTriggered(Point position)
        {
            // ⚠️ 本方法由钩子服务的延时定时器（线程池）调用，只允许"投递"。
            //    这里若用 Dispatcher.Invoke 同步等 UI 线程，钩子线程就会卡住，
            //    而钩子线程一卡，全系统的鼠标输入都要排队 —— 这正是用户报告的
            //    "按住中键后鼠标无响应"。
            try
            {
                var dispatcher = Dispatcher;
                if (dispatcher == null || dispatcher.HasShutdownStarted) return;

                dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Normal, new Action(() =>
                {
                    try
                    {
                        ShowMenuAt(position);
                    }
                    catch (Exception ex)
                    {
                        Log($"ShowMenuAt error: {ex.Message}\n{ex.StackTrace}");
                        AbortMenuOverlay();
                    }
                }));
            }
            catch (Exception ex)
            {
                Log($"OnMiddleButtonTriggered error: {ex.Message}");
            }
        }

        /// <summary>
        /// 在 UI 线程上真正弹出菜单。抽出来是为了让异常兜底一处收口：
        /// 一旦 ShowAt 中途失败，必须把已经显示/已捕获鼠标的窗口收干净，
        /// 否则会留下一个透明全屏窗口吞掉所有点击（症状也是"鼠标没反应"）。
        /// </summary>
        private void ShowMenuAt(Point position)
        {
            // 触发延时到期时用户可能已经松手：松手事件走的是另一条线程，
            // 若此时仍弹出菜单，就没有后续的 UP 来关闭它 —— 菜单会一直挂着。
            if (_mouseHookService != null && !_mouseHookService.IsMiddleButtonDown)
            {
                LogVerbose("Skip showing menu: middle button already released");
                return;
            }

            var hookErrors = _mouseHookService?.DrainHookErrors();
            if (!string.IsNullOrEmpty(hookErrors))
            {
                Log(hookErrors);
            }

            // 复用窗口：旧实现每次触发都 Close 掉再 new 一个，
            // 等于每次手势都重建一次 Window + HWND + 整棵树。
            var win = _menuOverlayWindow;
            if (win == null || !win.IsLoaded)
            {
                win = new UI.MenuOverlayWindow();
                _menuOverlayWindow = win;
                win.ActionSelected += OnActionSelected;
                win.Closed += (s, e) =>
                {
                    if (ReferenceEquals(_menuOverlayWindow, s)) _menuOverlayWindow = null;
                };
            }

            win.ShowAt(position);
        }

        private void AbortMenuOverlay()
        {
            var win = _menuOverlayWindow;
            _menuOverlayWindow = null;
            if (win == null) return;

            try
            {
                win.ForceCleanup();
                // 必须真的关掉：只丢引用会留下一个隐藏但存活的 Window，
                // 它仍是最顶层窗口，且会让 ShutdownMode 的计算变得不可预期。
                win.Close();
            }
            catch (Exception ex)
            {
                Log($"AbortMenuOverlay error: {ex.Message}");
            }
        }

        private void OnMiddleButtonReleased()
        {
            try
            {
                var dispatcher = Dispatcher;
                if (dispatcher == null || dispatcher.HasShutdownStarted) return;

                // 同样只允许投递：这里原先用 Dispatcher.Invoke 同步等 UI，
                // 而 UI 线程当时正卡在 HideAnimated 的 Wait(200) 里 —— 两处叠加，
                // 一次松手就能冻结鼠标 200ms 以上。
                dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Normal, new Action(() =>
                {
                    try
                    {
                        var win = _menuOverlayWindow;
                        if (win != null && win.IsVisible)
                        {
                            win.ExecuteAction();
                        }
                        else
                        {
                            LogVerbose("Release: no visible menu window");
                        }
                    }
                    catch (Exception ex)
                    {
                        Log($"ExecuteAction error: {ex.Message}\n{ex.StackTrace}");
                        AbortMenuOverlay();
                    }
                }));
            }
            catch (Exception ex)
            {
                Log($"OnMiddleButtonReleased error: {ex.Message}");
            }
        }

        private void OnXuanKongSiTriggered(XuanKongSiTriggerKey triggerKey)
        {
            try
            {
                // ⚠️ 本方法由键盘钩子线程调用：只能投递，不能同步等 UI 线程，
                //    否则整块键盘输入都会跟着卡（与鼠标中键那条链是同一个错误）。
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Normal, new Action(() =>
                {
                    if (_xuanKongSiConfig?.Enabled != true)
                    {
                        return;
                    }

                    // If already visible, ignore (hide is handled by ESC).
                    if (_xuanKongSiOverlayWindow != null && _xuanKongSiOverlayWindow.IsVisible)
                    {
                        return;
                    }

                    _xuanKongSiOverlayWindow?.Close();
                    _xuanKongSiOverlayWindow = new UI.XuanKongSiOverlayWindow();

                    var cfg = _xuanKongSiConfig ?? new XuanKongSiConfig();
                    var showCfg = new XuanKongSiConfig
                    {
                        Enabled = cfg.Enabled,
                        Scheme = cfg.Scheme,
                        HoldDurationMs = cfg.HoldDurationMs,
                        TriggerKey = triggerKey,
                        ContentType = cfg.ContentType,
                        TextXaml = cfg.TextXaml,
                        ImageFileName = cfg.ImageFileName,
                        WebUrl = cfg.WebUrl
                    };

                    _xuanKongSiOverlayWindow.ShowLayout(showCfg);
                }));
            }
            catch (Exception ex)
            {
                Log($"OnXuanKongSiTriggered error: {ex.Message}");
            }
        }

        private void OnXuanKongSiEscape()
        {
            try
            {
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Normal, new Action(() =>
                {
                    if (_xuanKongSiOverlayWindow != null && _xuanKongSiOverlayWindow.IsVisible)
                    {
                        HideXuanKongSiOverlay();
                    }
                }));
            }
            catch (Exception ex)
            {
                Log($"OnXuanKongSiEscape error: {ex.Message}");
            }
        }

        private void HideXuanKongSiOverlay()
        {
            var win = _xuanKongSiOverlayWindow;
            if (win == null) return;

            // Clear reference only after hide animation completes.
            win.HiddenCompleted += (s, e) =>
            {
                try
                {
                    if (ReferenceEquals(_xuanKongSiOverlayWindow, win))
                    {
                        _xuanKongSiOverlayWindow = null;
                    }
                }
                catch { }
            };

            win.HideOverlayAnimated();
        }

        private void OnXuanKongSiReleased()
        {
            try
            {
                // 目前未订阅（隐藏走 ESC 与 OnXuanKongSiEscape），保留但同样只投递：
                // 万一将来接到钩子线程上，也不会把键盘输入拖住。
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Normal, new Action(() =>
                {
                    var win = _xuanKongSiOverlayWindow;
                    if (win == null) return;

                    // Clear reference only after hide animation completes.
                    win.HiddenCompleted += (s, e) =>
                    {
                        try
                        {
                            if (ReferenceEquals(_xuanKongSiOverlayWindow, win))
                            {
                                _xuanKongSiOverlayWindow = null;
                            }
                        }
                        catch { }
                    };

                    win.HideOverlayAnimated();
                }));
            }
            catch (Exception ex)
            {
                Log($"OnXuanKongSiReleased error: {ex.Message}");
            }
        }

        private void OnActionSelected(Models.WindowAction action)
        {
            try
            {
                // 使用中键按下瞬间锁定的目标窗口，而不是此刻的前台窗口。
                // 菜单弹出后前台窗口可能已变成菜单自身或别的窗口，实时取值会打错对象。
                IntPtr target = _mouseHookService?.TargetWindow ?? IntPtr.Zero;
                Log($"Action selected: {action}, target window: {target}");

                var service = _windowManagementService;
                if (service == null) return;

                // ⚠️ 窗口操作全是跨进程 Win32 调用，与 UI 线程毫无关系，必须挪到线程池：
                //    · ShowWindow 是同步的，目标程序忙时会一直等；
                //    · ExecuteSystemSnap 里有 Thread.Sleep(110) × n。
                //    旧实现在 UI 线程上跑这些，而钩子线程当时又用 Dispatcher.Invoke
                //    等 UI 线程 —— 一条链下来就是每次手势冻结数百毫秒到数秒。
                Task.Run(() =>
                {
                    _actionGate.Wait();
                    try
                    {
                        service.ExecuteAction(action, target);
                    }
                    catch (Exception ex)
                    {
                        Log($"ExecuteAction error: {ex.Message}");
                    }
                    finally
                    {
                        _actionGate.Release();
                    }
                });
            }
            catch (Exception ex)
            {
                Log($"OnActionSelected error: {ex.Message}");
            }
        }

        /// <summary>
        /// 按住中键期间的左键 = 取消本次手势。
        ///
        /// 走全局钩子而不是依赖 WPF 的窗口内事件：覆盖层现在不抢前台，
        /// 能否收到 WPF 鼠标事件取决于 Mouse.Capture 是否真的生效；
        /// 而钩子本来就能看到每一次左键，这条路径是确定可用的。
        /// </summary>
        private void OnGlobalLeftButtonDown(Point position)
        {
            try
            {
                var dispatcher = Dispatcher;
                if (dispatcher == null || dispatcher.HasShutdownStarted) return;

                dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Normal, new Action(() =>
                {
                    try
                    {
                        var win = _menuOverlayWindow;
                        if (win != null && win.IsVisible)
                        {
                            win.Cancel();
                        }
                    }
                    catch (Exception ex)
                    {
                        Log($"Cancel menu error: {ex.Message}");
                    }
                }));
            }
            catch { }
        }

        /// <summary>
        /// 全局鼠标移动（钩子推送）。仅在菜单可见时转发给菜单窗口更新高亮。
        ///
        /// ⚠️ 这条路径每秒可能被调用上千次（高回报率鼠标按住中键时），所以：
        ///   1. 最多只保留**一个**在途的 UI 更新，中间的移动直接丢弃 ——
        ///      反正只有最后一帧的位置有意义；
        ///   2. 坐标用单个 long 打包后原子发布，避免 (x,y) 被分两次读写导致撕裂；
        ///   3. 可见性判断放进 UI 线程，不在钩子线程读 WPF 对象的属性。
        /// </summary>
        private void OnGlobalMouseMoved(Point position)
        {
            try
            {
                long packed = ((long)(int)position.X << 32) | (uint)(int)position.Y;
                Volatile.Write(ref _lastMovePacked, packed);

                // 已经有一个在途更新 → 直接丢弃本次（位置已被上面这行覆盖）
                if (Interlocked.Exchange(ref _movePending, 1) == 1) return;

                var dispatcher = Dispatcher;
                if (dispatcher == null || dispatcher.HasShutdownStarted)
                {
                    Volatile.Write(ref _movePending, 0);
                    return;
                }

                dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
                {
                    // 先清标志：清理期间新到的移动会再排一次，不会漏掉最后一帧
                    Volatile.Write(ref _movePending, 0);

                    try
                    {
                        var overlay = _menuOverlayWindow;
                        if (overlay == null || !overlay.IsVisible) return;

                        long p = Volatile.Read(ref _lastMovePacked);
                        int x = (int)(p >> 32);
                        int y = (int)(uint)(p & 0xFFFFFFFF);
                        overlay.UpdateHighlightFromScreen(new Point(x, y));
                    }
                    catch { }
                }));
            }
            catch
            {
                Volatile.Write(ref _movePending, 0);
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try
            {
                // 清理核心服务：只调 Dispose（它内部会 Stop）。旧实现在这里
                // Stop + Dispose 各调一遍，等于重复 Join 1000ms、重复 Unhook。
                _mouseHookService?.Dispose();
                _keyboardHookService?.Dispose();
                _menuOverlayWindow?.Close();
                _xuanKongSiOverlayWindow?.Close();
                Log("Core services cleaned up");
                
                if (_notifyIcon != null)
                {
                    _notifyIcon.Visible = false;
                    _notifyIcon.Dispose();
                    _notifyIcon = null;
                }
            }
            catch (Exception ex)
            {
                Log($"OnExit cleanup error: {ex.Message}");
            }
            base.OnExit(e);

            // 进程退出前把日志句柄收掉，避免最后几行留在缓冲区
            lock (_logLock)
            {
                try
                {
                    _logWriter?.Flush();
                    _logWriter?.Dispose();
                    _logWriter = null;
                }
                catch { }
            }
        }

        private void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
        {
            Log($"DispatcherUnhandledException: {e.Exception.Message}\n{e.Exception.StackTrace}");
            e.Handled = true;
        }

        private void OnCurrentDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            var exception = e.ExceptionObject as Exception;
            Log($"UnhandledException: {exception?.Message}\n{exception?.StackTrace}");
        }

        /// <summary>
        /// 诊断日志总开关（默认关闭）。打开方式（二选一）：
        ///   - 程序目录放一个空文件 `diagnostic.flag`；
        ///   - 设环境变量 `WINLOOP_DIAGNOSTIC=1`。
        ///
        /// 打开后会额外写入：高亮判定过程、钩子回调耗时（&gt;3ms）、配置全文。
        /// 排查完请关掉 —— 它会显著增大日志体积。
        /// </summary>
        public static bool DiagnosticHighlightLogging { get; private set; }

        /// <summary>
        /// 钩子回调耗时埋点（默认关闭）。
        ///
        /// 钩子回调是"全系统鼠标/键盘的必经之路"，它的耗时不看不知道：
        /// 正常应在 50µs 以内，一旦某次超过 3ms，用户就会感觉到鼠标顿一下。
        /// 打开后 <see cref="SystemIntegration.MouseHookService"/> 会统计并在超阈值时落一行日志。
        ///
        /// ⚠️ 注意它本身会让钩子多做一次日志写入，只在排查时开。
        /// </summary>
        public static bool DiagnosticHookLogging { get; private set; }

        private static void InitDiagnosticFlag()
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                bool flagFile =
                    !string.IsNullOrEmpty(baseDir) &&
                    File.Exists(Path.Combine(baseDir, "diagnostic.flag"));

                string env = Environment.GetEnvironmentVariable("WINLOOP_DIAGNOSTIC");
                bool envFlag = !string.IsNullOrEmpty(env) && env != "0";

                if (flagFile || envFlag)
                {
                    DiagnosticHighlightLogging = true;
                    DiagnosticHookLogging = true;
                }
            }
            catch
            {
                // 诊断开关失败不影响正常功能
            }

            if (DiagnosticHighlightLogging)
            {
                Log("Diagnostic logging enabled (highlight + hook timing + verbose config)");
            }
        }

        /// <summary>
        /// 写日志。始终写入（用于错误与关键状态）。
        ///
        /// 实现要点（旧实现在这三点上都有问题）：
        ///   1. **单写入器**：整进程只持有一个 StreamWriter，用 _logLock 串行化。
        ///      旧实现每次 new StreamWriter(path, true)，两个线程并发写时后到的那个
        ///      必然抛 IOException，然后被 catch 掉 —— 日志静默丢失。
        ///   2. **不落每次 open/close**：文件常开，避免杀软实时扫描把每次写放大成几十毫秒。
        ///   3. **轮转**：超过 2MB 滚成 log.txt.1，日志不会再无限增长。
        ///
        /// ⚠️ 仍然不要在钩子回调里调用它（会拿 _logLock）。钩子内部的信息走
        ///    MouseHookService.DrainHookErrors / DiagnosticHookLogging。
        /// </summary>
        public static void Log(string message)
        {
            WriteLog(message);
        }

        /// <summary>
        /// 仅在诊断开关打开时写入。用于高频、低价值的流水日志
        /// （高亮切换、配置全文、每次手势的分步打点等）。
        /// </summary>
        public static void LogVerbose(string message)
        {
            if (!DiagnosticHighlightLogging) return;
            WriteLog(message);
        }

        private static void WriteLog(string message)
        {
            lock (_logLock)
            {
                try
                {
                    EnsureLogWriter();
                    if (_logWriter == null) return;

                    string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}";
                    _logWriter.WriteLine(line);

                    // 只 Flush 到操作系统缓冲（不做 fsync）：崩溃后仍能拿到最后几行，
                    // 但不会每次写都同步落盘。
                    _logWriter.Flush();

                    _logBytes += line.Length + 2;
                    if (_logBytes >= LogMaxBytes)
                    {
                        RotateLog();
                    }
                }
                catch
                {
                    // 写失败就丢弃本次日志并释放句柄，下次调用重新打开。
                    // 绝不再往控制台写（WinExe 没有控制台，那一行本身也是噪音）。
                    try
                    {
                        _logWriter?.Dispose();
                    }
                    catch { }
                    _logWriter = null;
                }
            }
        }

        private static void EnsureLogWriter()
        {
            if (_logWriter != null) return;

            if (string.IsNullOrEmpty(_logFilePath))
            {
                _logFilePath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "WinLoop", "log.txt");
            }

            var dir = Path.GetDirectoryName(_logFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            // FileShare.ReadWrite：允许外部工具（tail / 编辑器）在程序运行时读取日志。
            var stream = new FileStream(_logFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            _logWriter = new StreamWriter(stream, new UTF8Encoding(false));
            _logBytes = stream.Length;
        }

        private static void RotateLog()
        {
            try
            {
                _logWriter?.Dispose();
            }
            catch { }
            _logWriter = null;

            try
            {
                string bak = _logFilePath + ".1";
                if (File.Exists(bak)) File.Delete(bak);
                if (File.Exists(_logFilePath)) File.Move(_logFilePath, bak);
            }
            catch
            {
                // 轮转失败不影响继续写（下一次 EnsureLogWriter 会接着往原文件追加）
            }

            _logBytes = 0;
            try
            {
                EnsureLogWriter();
            }
            catch
            {
                _logWriter = null;
            }
        }
    }
}

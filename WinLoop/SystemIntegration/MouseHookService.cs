using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace WinLoop.SystemIntegration
{
    /// <summary>
    /// 全局鼠标钩子服务，用于监听鼠标中键按下/松开事件。
    ///
    /// ================== 铁律：钩子回调里只做「读结构体 + 置标志 + 抛事件」 ==================
    ///
    /// WH_MOUSE_LL 的回调由系统在**安装钩子的那个线程**上串行调用，并且在它返回之前，
    /// **整个系统的鼠标输入都要排队等它**。回调里做任何可能阻塞的事（写文件、
    /// Dispatcher.Invoke、抢锁、ShowWindow），用户看到的就是"鼠标定住不动"。
    /// 系统还有 LowLevelHooksTimeout：回调超时会被**直接摘掉钩子且不通知**。
    ///
    /// 因此本类的硬约束：
    ///   1. 不写日志文件（诊断开关打开时除外）；
    ///   2. 不同步跨线程 —— 事件订阅方只允许用 BeginInvoke；
    ///   3. 目标窗口解析、延时触发都在线程池上跑，不在钩子线程上跑。
    ///
    /// 2026-12 修复的三处卡顿根因（"按中键偶尔卡死鼠标"的直接来源）：
    ///   - 每次按下 new 一个 System.Timers.Timer，只在**下次**按下时 Dispose；
    ///   - 回调里 8~10 次 App.Log，而 Log 每次都 new StreamWriter 做完整开/关文件；
    ///   - 按下瞬间用 5 个 user32 调用同步解析目标窗口。
    /// </summary>
    public class MouseHookService : IDisposable
    {
        private IntPtr _hookId = IntPtr.Zero;
        private LowLevelMouseProc _mouseProc;
        private Thread _hookThread;
        private volatile uint _hookThreadId;
        private volatile bool _isDisposed;

        /// <summary>
        /// 一次"按下"的上下文。做成不可变对象整体发布，是为了避免
        /// (X,Y) 两个 int 被分两次写、定时器线程读到半新半旧的坐标。
        /// </summary>
        private sealed class DownState
        {
            public int X;
            public int Y;
            public int Generation;
        }

        private DownState _down = new DownState();
        private int _isMiddleButtonDown;        // 0/1，用 Interlocked/Volatile 访问
        private int _generation;                // 每次按下 +1；松开也 +1，用来作废在途的延时触发
        private int _triggerFiredGeneration;    // 已经真正弹出过菜单的代次（供中键抑制判断）
        private System.Threading.Timer _triggerTimer;
        private IntPtr _targetWindow;
        private int _hookErrorCount;
        private string _lastHookError;

        public event Action<Point> MiddleButtonTriggered;
        public event Action MiddleButtonReleased;

        /// <summary>
        /// 菜单显示期间的鼠标移动事件（坐标已转换为 WPF 逻辑坐标）。
        /// ⚠️ 订阅方必须立即返回：这条路径每秒可能被调用上千次（高回报率鼠标），
        /// 任何同步工作都会直接变成系统级鼠标延迟。
        /// </summary>
        public event Action<Point> MouseMoved;

        /// <summary>
        /// 按住中键期间收到左键按下（用于"左键取消菜单"）。
        ///
        /// 为什么不交给 WPF 的 PreviewMouseLeftButtonDown 就完事：
        /// 覆盖层现在**不抢前台**，能否收到 WPF 鼠标事件取决于 Mouse.Capture
        /// 是否真的生效。把取消动作挂在钩子上，就不再有这个依赖 ——
        /// 全局钩子本来就能看到每一次左键，这是最可靠的一条路径。
        /// </summary>
        public event Action<Point> LeftButtonDown;

        /// <summary>
        /// 中键按下瞬间鼠标所指的窗口句柄。菜单打开期间保持不变，
        /// 松开中键时应使用该句柄而不是重新取前台窗口。
        /// </summary>
        public IntPtr TargetWindow => _targetWindow;

        /// <summary>
        /// 中键此刻是否处于按下状态。App 用它判断
        /// 「延时触发到达时用户是不是已经松手了」（见 OnMiddleButtonTriggered）。
        /// </summary>
        public bool IsMiddleButtonDown => Volatile.Read(ref _isMiddleButtonDown) != 0;

        public int TriggerDelayMs { get; set; } = 200;

        /// <summary>
        /// 手势期间是否吞掉中键（默认关）。
        /// 打开后：按下即拦截，避免目标程序（浏览器等）启动中键自动滚动；
        /// 若在延时内就松开（= 用户只是普通中键点击），则补发一次真实中键点击。
        /// 默认关闭是因为它改变用户既有习惯，需要显式开启。
        /// </summary>
        public bool SuppressMiddleClick { get; set; }

        public int HookErrorCount => Volatile.Read(ref _hookErrorCount);

        private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public MOUSEINPUT mi;
        }

        private const int WH_MOUSE_LL = 14;
        private const int WM_MBUTTONDOWN = 0x0207;
        private const int WM_MBUTTONUP = 0x0208;
        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_MOUSEMOVE = 0x0200;
        private const int WM_QUIT = 0x0012;
        private const int HC_ACTION = 0;
        private const uint GA_ROOT = 2;
        private const int VK_MBUTTON = 0x04;
        private const uint INPUT_MOUSE = 0;
        private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
        private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;

        /// <summary>
        /// 补发合成中键时打在 dwExtraInfo 上的标记，用来在钩子里认出自己发的输入，
        /// 否则会自我递归（合成点击又被当成一次新手势）。
        /// </summary>
        private const int SyntheticMark = 0x574C4D42; // 'WLMB'

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(POINT point);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr GetDesktopWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr GetShellWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostThreadMessage(uint idThread, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        /// <summary>
        /// 解析鼠标所在位置的顶层窗口。会过滤掉桌面、任务栏与 WinLoop 自身的窗口，
        /// 这些情况下回退到当前前台窗口。
        /// <para>
        /// ⚠️ 只在**线程池**上调用（见 OnTriggerTimer），不要在钩子回调里调用：
        /// 这里 5 个 user32 往返，放在钩子里就是给全系统鼠标加延迟。
        /// </para>
        /// </summary>
        private static IntPtr ResolveTargetWindow(int x, int y)
        {
            IntPtr hwnd = IntPtr.Zero;
            try
            {
                var pt = new POINT { X = x, Y = y };
                IntPtr hit = WindowFromPoint(pt);
                if (hit != IntPtr.Zero)
                {
                    hwnd = GetAncestor(hit, GA_ROOT);
                    if (hwnd == IntPtr.Zero)
                    {
                        hwnd = hit;
                    }
                }
            }
            catch (Exception ex)
            {
                App.Log($"ResolveTargetWindow failed: {ex.Message}");
            }

            // 过滤：桌面 / 任务栏 / 自身进程的窗口都不是有效操作目标
            if (IsInvalidTarget(hwnd))
            {
                IntPtr fg = GetForegroundWindow();
                if (!IsInvalidTarget(fg))
                {
                    return fg;
                }
                return IntPtr.Zero;
            }

            return hwnd;
        }

        private static bool IsInvalidTarget(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                return true;
            }

            try
            {
                if (hwnd == GetDesktopWindow() || hwnd == GetShellWindow())
                {
                    return true;
                }

                // 任务栏窗口类名为 Shell_TrayWnd / Shell_SecondaryTrayWnd
                var sb = new System.Text.StringBuilder(256);
                GetClassName(hwnd, sb, sb.Capacity);
                string cls = sb.ToString();
                if (cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd")
                {
                    return true;
                }

                // 过滤 WinLoop 自身进程的窗口（菜单覆盖层等）
                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (pid == GetCurrentProcessId())
                {
                    return true;
                }
            }
            catch
            {
                // 解析失败时按无效目标处理，走回退逻辑
                return true;
            }

            return false;
        }

        public MouseHookService()
        {
            _mouseProc = HookCallback;
        }

        public void Start()
        {
            if (Interlocked.CompareExchange(ref _hookId, IntPtr.Zero, IntPtr.Zero) != IntPtr.Zero)
            {
                return; // 已启动
            }
            if (_hookThread != null && _hookThread.IsAlive)
            {
                return;
            }

            _hookThread = new Thread(() =>
            {
                try
                {
                    _hookThreadId = GetCurrentThreadId();
                    App.Log("Mouse hook thread starting...");
                    using (var curProcess = Process.GetCurrentProcess())
                    using (var curModule = curProcess.MainModule)
                    {
                        _hookId = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, GetModuleHandle(curModule.ModuleName), 0);
                    }

                    if (_hookId == IntPtr.Zero)
                    {
                        int error = Marshal.GetLastWin32Error();
                        App.Log($"Failed to install mouse hook, error code: {error}");
                        return;
                    }

                    App.Log($"Mouse hook installed successfully, hookId={_hookId}");

                    // 消息循环。只有这个循环在跑，钩子回调才会被投递。
                    System.Windows.Forms.Application.Run();
                }
                catch (Exception ex)
                {
                    App.Log($"Mouse hook thread error: {ex.Message}");
                }
                finally
                {
                    var hook = Interlocked.Exchange(ref _hookId, IntPtr.Zero);
                    if (hook != IntPtr.Zero)
                    {
                        UnhookWindowsHookEx(hook);
                    }
                    _hookThreadId = 0;
                }
            })
            {
                IsBackground = true,
                // 不用 Highest：钩子的要求是"回调快"，不是"抢 CPU"。
                // 拉到 Highest 只会让 UI / 渲染线程更难拿到时间片，卡顿时更卡。
                Priority = ThreadPriority.AboveNormal,
                Name = "MouseHook线程"
            };

            _hookThread.Start();
        }

        public void Stop()
        {
            DisarmTrigger();

            Volatile.Write(ref _isMiddleButtonDown, 0);
            Interlocked.Increment(ref _generation);

            // 先摘钩子，再停消息循环。
            // 顺序反过来的话，消息循环退出后到 finally 里 Unhook 之间有一个短暂窗口：
            // 钩子还挂着但已没有线程在处理回调 —— 这段时间的鼠标输入会被系统排队等待。
            var hook = Interlocked.Exchange(ref _hookId, IntPtr.Zero);
            if (hook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(hook);
            }

            var thread = _hookThread;
            _hookThread = null;

            if (thread != null && thread.IsAlive)
            {
                // ⚠️ 这里原来调的是 Application.ExitThread()：它给**当前线程**投 WM_QUIT，
                // 而当前线程通常是 UI 线程 —— 既停不掉钩子线程（Join 必然等满 1000ms），
                // 又会把主消息循环一起关掉。正确做法是给钩子线程定向投 WM_QUIT。
                uint tid = _hookThreadId;
                if (tid != 0)
                {
                    PostThreadMessage(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                }
                thread.Join(1000);
            }
        }

        // ==================== 延时触发（全部跑在线程池上） ====================

        /// <summary>
        /// 武装一次延时触发。定时器用完即换新的并 Dispose 旧的，
        /// 不会像原来那样"每次按下 new 一个、只在下次按下时才释放"。
        /// </summary>
        private void ArmTrigger(int generation)
        {
            int delay = TriggerDelayMs;
            if (delay < 0) delay = 0;

            var timer = new System.Threading.Timer(OnTriggerTimer, generation, Timeout.Infinite, Timeout.Infinite);
            var old = Interlocked.Exchange(ref _triggerTimer, timer);
            old?.Dispose();

            timer.Change(delay, Timeout.Infinite);
        }

        private void DisarmTrigger()
        {
            var old = Interlocked.Exchange(ref _triggerTimer, null);
            old?.Dispose();
        }

        /// <summary>
        /// 延时触发回调。运行在线程池，不占用钩子线程 ——
        /// 目标窗口解析这类 user32 往返放在这里才是安全的位置。
        /// </summary>
        private void OnTriggerTimer(object state)
        {
            if (!(state is int)) return;
            int generation = (int)state;

            // 代次校验：期间只要发生过一次松开（或新的按下），本次触发即为过期。
            if (generation != Volatile.Read(ref _generation)) return;
            if (Volatile.Read(ref _isMiddleButtonDown) == 0) return;

            // 物理键态自愈：若系统丢了 WM_MBUTTONUP，标志位会永远停在"按下"，
            // 之后每次移动都在推送事件。这里用真实键态兜底复位。
            if ((GetAsyncKeyState(VK_MBUTTON) & 0x8000) == 0)
            {
                App.Log("Middle button state self-healed (WM_MBUTTONUP was lost)");
                Volatile.Write(ref _isMiddleButtonDown, 0);
                Interlocked.Increment(ref _generation);
                RaiseReleased();
                return;
            }

            var down = Volatile.Read(ref _down);
            if (down == null || down.Generation != generation) return;

            // 按下瞬间的坐标此时才去解析目标窗口：坐标仍是按下那一刻的，
            // 语义不变，代价从"钩子里 5 次 user32"变成"池线程 5 次 user32"。
            IntPtr target = ResolveTargetWindow(down.X, down.Y);

            // 解析期间可能已经松手，抛事件前再校验一次。
            if (generation != Volatile.Read(ref _generation)) return;
            if (Volatile.Read(ref _isMiddleButtonDown) == 0) return;

            _targetWindow = target;
            Interlocked.Exchange(ref _triggerFiredGeneration, generation);

            var handler = MiddleButtonTriggered;
            if (handler != null)
            {
                try
                {
                    handler(new Point(down.X, down.Y));
                }
                catch (Exception ex)
                {
                    App.Log($"MiddleButtonTriggered handler error: {ex.Message}");
                }
            }
        }

        private void RaiseReleased()
        {
            var handler = MiddleButtonReleased;
            if (handler == null) return;
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                // 这条路径可能就在钩子线程上（WM_MBUTTONUP），不能写日志文件，
                // 只记进错误计数，由 UI 侧 DrainHookErrors 取走。
                _lastHookError = "MiddleButtonReleased: " + ex.Message;
                Interlocked.Increment(ref _hookErrorCount);
            }
        }

        // ==================== 补发中键（SuppressMiddleClick 专用） ====================

        /// <summary>
        /// 手势期间被吞掉、但其实只是一次普通中键点击时，把这次点击补发给系统。
        /// 光标不动（就在原地），事件带 <see cref="SyntheticMark"/> 以便本钩子忽略。
        /// </summary>
        private void ReplayMiddleClick()
        {
            try
            {
                var inputs = new INPUT[2];
                inputs[0].type = INPUT_MOUSE;
                inputs[0].mi.dwFlags = MOUSEEVENTF_MIDDLEDOWN;
                inputs[0].mi.dwExtraInfo = new IntPtr(SyntheticMark);
                inputs[1].type = INPUT_MOUSE;
                inputs[1].mi.dwFlags = MOUSEEVENTF_MIDDLEUP;
                inputs[1].mi.dwExtraInfo = new IntPtr(SyntheticMark);

                SendInput(2, inputs, Marshal.SizeOf(typeof(INPUT)));
            }
            catch (Exception ex)
            {
                // 本方法由钩子线程调用（WM_MBUTTONUP 分支），同样不能写文件
                _lastHookError = "ReplayMiddleClick: " + ex.Message;
                Interlocked.Increment(ref _hookErrorCount);
            }
        }

        private static bool IsSynthetic(MSLLHOOKSTRUCT hs)
        {
            return hs.dwExtraInfo == new IntPtr(SyntheticMark);
        }

        // ==================== 钩子回调 ====================

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            long startTimestamp = Stopwatch.GetTimestamp();
            bool suppress = false;

            try
            {
                if (nCode >= HC_ACTION)
                {
                    suppress = ProcessHookMessage(wParam, lParam);
                }
            }
            catch (Exception ex)
            {
                // ⚠️ 钩子里不写文件、不打日志（任何 I/O 都会变成全系统鼠标延迟）。
                // 只记次数与最后一条消息，由 UI 侧择机取走。
                Interlocked.Increment(ref _hookErrorCount);
                _lastHookError = ex.Message;
            }

            // 诊断埋点：默认关闭。开启后统计每次回调耗时，超过阈值才落日志。
            if (App.DiagnosticHookLogging)
            {
                ReportHookCost(wParam, startTimestamp);
            }

            // 返回非 0 表示吞掉该消息，不再传给后续钩子与目标窗口。
            if (suppress) return (IntPtr)1;

            return CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        /// <summary>
        /// 处理一条钩子消息。返回值 = 是否吞掉（不传给目标窗口）。
        /// 本方法必须保持微秒级：只允许读结构体、改字段、抛事件。
        /// </summary>
        private bool ProcessHookMessage(IntPtr wParam, IntPtr lParam)
        {
            int msg = wParam.ToInt32();
            if (msg != WM_MBUTTONDOWN && msg != WM_MBUTTONUP &&
                msg != WM_MOUSEMOVE && msg != WM_LBUTTONDOWN)
            {
                return false;
            }

            var hs = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);

            // 自己补发的合成点击不能当成新手势，否则无限递归。
            if (IsSynthetic(hs))
            {
                return false;
            }

            if (msg == WM_LBUTTONDOWN)
            {
                // 只在按住中键（= 菜单开着）时才有意义，其余情况直接放过
                if (Volatile.Read(ref _isMiddleButtonDown) == 0) return false;

                var leftHandler = LeftButtonDown;
                if (leftHandler != null)
                {
                    try
                    {
                        leftHandler(new Point(hs.pt.X, hs.pt.Y));
                    }
                    catch (Exception ex)
                    {
                        _lastHookError = "LeftButtonDown: " + ex.Message;
                        Interlocked.Increment(ref _hookErrorCount);
                    }
                }
                return false;
            }

            if (msg == WM_MOUSEMOVE)
            {
                // 只在按住中键期间推送移动。订阅方（App）负责合并与切线程。
                if (Volatile.Read(ref _isMiddleButtonDown) == 0) return false;

                var moveHandler = MouseMoved;
                if (moveHandler != null)
                {
                    try
                    {
                        moveHandler(new Point(hs.pt.X, hs.pt.Y));
                    }
                    catch (Exception ex)
                    {
                        _lastHookError = "MouseMoved: " + ex.Message;
                        Interlocked.Increment(ref _hookErrorCount);
                    }
                }
                return false;
            }

            if (msg == WM_MBUTTONDOWN)
            {
                int generation = Interlocked.Increment(ref _generation);

                // 先发布坐标上下文，再置"按下"标志并武装定时器。
                Volatile.Write(ref _down, new DownState
                {
                    X = hs.pt.X,
                    Y = hs.pt.Y,
                    Generation = generation
                });

                Volatile.Write(ref _isMiddleButtonDown, 1);
                ArmTrigger(generation);

                return SuppressMiddleClick;
            }

            // WM_MBUTTONUP
            bool wasDown = Volatile.Read(ref _isMiddleButtonDown) != 0;
            int upGeneration = Volatile.Read(ref _generation);

            // 先作废定时器与代次，再抛事件：保证"松手之后不会再补弹一次菜单"。
            if (wasDown)
            {
                Volatile.Write(ref _isMiddleButtonDown, 0);
                Interlocked.Increment(ref _generation);
                DisarmTrigger();
            }

            // 手势被吞掉了，但延时内就松开 = 用户只想普通点一下中键，补发回去。
            if (SuppressMiddleClick && wasDown &&
                Volatile.Read(ref _triggerFiredGeneration) != upGeneration)
            {
                ReplayMiddleClick();
            }

            if (wasDown)
            {
                RaiseReleased();
            }

            return SuppressMiddleClick;
        }

        /// <summary>
        /// 钩子回调耗时统计。只在 App.DiagnosticHookLogging 打开时执行，
        /// 阈值 3ms —— 正常应在 50µs 以内，超过 3ms 就会肉眼可见地拖慢鼠标。
        /// </summary>
        private void ReportHookCost(IntPtr wParam, long startTimestamp)
        {
            double microseconds = (Stopwatch.GetTimestamp() - startTimestamp) * 1_000_000.0 / Stopwatch.Frequency;
            if (microseconds >= 3000.0)
            {
                App.Log($"[HOOK-SLOW] msg=0x{wParam.ToInt32():X} cost={microseconds:0}us");
            }
        }

        /// <summary>
        /// 取走并清空钩子内部累积的错误（供 UI 侧写日志，避免在钩子里做 I/O）。
        /// </summary>
        public string DrainHookErrors()
        {
            int count = Interlocked.Exchange(ref _hookErrorCount, 0);
            if (count == 0) return null;

            string last = _lastHookError;
            _lastHookError = null;
            return $"钩子回调内部异常 {count} 次，最后一条：{last}";
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            Stop();
        }
    }
}

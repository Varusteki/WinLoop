using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using WinLoop.Config;
using WinLoop.Menus;
using WinLoop.Models;

namespace WinLoop.UI
{
    public partial class MenuOverlayWindow : Window
    {
        private RadialMenu _currentMenu;
        private readonly ConfigManager _configManager;
        private AppConfig _config;
        private Point _centerPosition;
        private Point _logicalOrigin; // 窗口左上角的逻辑坐标（Canvas 原点）
        private Point _logicalCenter; // 菜单中心的 Canvas 内逻辑坐标
        private MenuItemPosition? _highlightedPosition;
        private ScaleTransform _menuScale;
        private bool _hidden;
        private DispatcherTimer _hideWatchdog;

        // 弹出/收起动画时长。取值偏短，避免掩盖"按下中键即出菜单"的即时感。
        private static readonly Duration ShowDuration = new Duration(TimeSpan.FromMilliseconds(120));
        private static readonly Duration HideDuration = new Duration(TimeSpan.FromMilliseconds(80));

        /// <summary>
        /// 窗口比菜单外接矩形外扩的一圈（逻辑像素）。
        /// 留出来是为了：① 菜单自身的描边/外扩系数不被窗口边缘裁掉；
        /// ② 抗锯齿边缘有 1~2px 的余量。
        /// </summary>
        private const double MenuPadding = 16.0;

        public event Action<WindowAction> ActionSelected;

        public MenuOverlayWindow()
        {
            InitializeComponent();
            _configManager = new ConfigManager();
            _config = _configManager.LoadConfig();

            // 兜底：窗口内的鼠标移动仍可用于更新高亮。
            // 主路径是全局钩子推送（见 App.OnGlobalMouseMoved），
            // 因为按住中键时 WPF 可能收不到 MouseMove。
            OverlayCanvas.MouseMove += OnMouseMove;
            OverlayCanvas.PreviewMouseLeftButtonDown += OnLeftButtonDown;
        }

        // ==================== 坐标系 ====================

        /// <summary>
        /// 把物理像素坐标换算为本窗口的 WPF 逻辑坐标。
        ///
        /// 鼠标钩子（WH_MOUSE_LL）报告的是物理像素，而 WPF 的 Left/Top/Width/Height
        /// 是逻辑单位。在 Per-Monitor V2 + 非 100% 缩放时两者不相等，
        /// 必须显式换算，否则菜单会偏离鼠标位置。
        /// </summary>
        private Point PhysicalToLogical(Point physical)
        {
            try
            {
                var source = PresentationSource.FromVisual(this);
                if (source?.CompositionTarget != null)
                {
                    var m = source.CompositionTarget.TransformFromDevice;
                    return m.Transform(physical);
                }
            }
            catch (Exception ex)
            {
                App.Log($"PhysicalToLogical failed: {ex.Message}");
            }
            // 换算不可用（窗口尚未有 PresentationSource）时按 1:1 处理
            return physical;
        }

        /// <summary>
        /// 指针所在显示器的缩放系数（1.0 = 100%）。
        ///
        /// 为什么要绕开 WPF 自己算：窗口尺寸/位置必须在 <c>Show()</c> **之前**定下来
        /// （否则会先铺满一次再缩，等于白建一个大表面），而这时窗口还没有
        /// PresentationSource，拿不到 <c>TransformFromDevice</c>。
        /// 所以先用 Win32 问一次显示器 DPI，Show 之后再拿窗口的实际值复核。
        /// </summary>
        private static double GetScaleForScreenPoint(Point physical)
        {
            try
            {
                var pt = new POINT { X = (int)physical.X, Y = (int)physical.Y };
                IntPtr monitor = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
                if (monitor != IntPtr.Zero)
                {
                    uint dpiX;
                    uint dpiY;
                    if (GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out dpiX, out dpiY) == 0 && dpiX > 0)
                    {
                        return dpiX / 96.0;
                    }
                }
            }
            catch
            {
                // shcore 不可用（Win7）时按 100% 处理，与旧行为一致
            }
            return 1.0;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private const int MDT_EFFECTIVE_DPI = 0;

        // ==================== 展示 ====================

        /// <summary>
        /// 在指定屏幕位置（物理像素）弹出菜单。
        ///
        /// ⚠️ 本方法是"要么完全成功、要么完全干净"的：中途任何一步抛异常，
        /// 都会走 <see cref="ForceCleanup"/> 把窗口收掉再往外抛。
        /// 旧实现在 Show() 之后才做初始化，一旦初始化抛异常，就会留下一个
        /// 已经显示、已经捕获鼠标的透明窗口挂在桌面上 —— 用户看到的就是
        /// "点什么都没反应"。
        /// </summary>
        public void ShowAt(Point screenPosition)
        {
            try
            {
                ShowAtCore(screenPosition);
            }
            catch (Exception ex)
            {
                App.Log($"ShowAt failed: {ex.Message}\n{ex.StackTrace}");
                ForceCleanup();
                throw;
            }
        }

        private void ShowAtCore(Point screenPosition)
        {
            // ---------- 1. 复位（窗口是复用的，每次都要回到初始态）----------
            _centerPosition = screenPosition;
            _highlightedPosition = null;
            _currentMenu = null;
            _hidden = false;

            // 上一次「取消」留下的淡出看门狗必须停掉：它会在 140ms 后无条件 CompleteHide()，
            // 若这期间又弹了一次菜单（连点中键），会把这个新窗口直接隐藏掉。
            StopHideWatchdog();

            OverlayCanvas.Children.Clear();
            OverlayCanvas.BeginAnimation(OpacityProperty, null);
            OverlayCanvas.Opacity = 1;
            OverlayCanvas.IsHitTestVisible = true;

            // ---------- 2. 先把菜单建出来 ----------
            // 窗口大小取决于菜单的真实半尺寸（各样式绘制留白不同，不能拿配置半径推算），
            // 所以必须先 Initialize 再决定窗口尺寸。
            _config = _configManager.LoadConfig();

            var factory = new RadialMenuFactory();
            var menu = factory.CreateMenu(_config.MenuStyle, _config);
            menu.Initialize(_config, new Point(0, 0));

            double menuRadius = menu.VisualRadius;
            if (menuRadius <= 0)
            {
                // 兜底：样式未正确上报半尺寸时按元素尺寸回退
                menuRadius = Math.Max(menu.Width, menu.Height) / 2;
            }
            if (menuRadius <= 0 || double.IsNaN(menuRadius) || double.IsInfinity(menuRadius))
            {
                throw new InvalidOperationException($"菜单尺寸无效（VisualRadius={menu.VisualRadius}）");
            }

            double half = menuRadius + MenuPadding;

            // ---------- 3. 摆窗口 ----------
            // 只覆盖「菜单外接矩形 + 余量」，不再铺满整个虚拟屏幕。
            // 旧实现是虚拟屏幕大小的 AllowsTransparency 分层窗口，WPF 每帧都要把
            // 整块位图重新上传给 DWM（4K 多屏下每帧几十 MB），这是菜单卡顿的
            // 渲染侧来源；而菜单本身只占屏幕的一小块。
            double scale = GetScaleForScreenPoint(screenPosition);
            Point logicalCenter = new Point(screenPosition.X / scale, screenPosition.Y / scale);

            this.WindowStartupLocation = WindowStartupLocation.Manual;
            this.Left = logicalCenter.X - half;
            this.Top = logicalCenter.Y - half;
            this.Width = half * 2;
            this.Height = half * 2;

            this.Show();

            // Show 之后窗口已有 PresentationSource，用它复核一次：
            // 若刚才估的显示器 DPI 与窗口实际落点不一致（混合 DPI 多屏的边界情形），
            // 以窗口的实际换算为准重新摆一次，避免菜单相对指针偏移。
            Point actualCenter = PhysicalToLogical(screenPosition);
            if (Math.Abs(actualCenter.X - logicalCenter.X) > 1.0 ||
                Math.Abs(actualCenter.Y - logicalCenter.Y) > 1.0)
            {
                App.Log($"DPI correction: estimated=({logicalCenter.X:0.#},{logicalCenter.Y:0.#}) " +
                        $"actual=({actualCenter.X:0.#},{actualCenter.Y:0.#})");
                logicalCenter = actualCenter;
                this.Left = logicalCenter.X - half;
                this.Top = logicalCenter.Y - half;
            }

            // Canvas 原点 = 窗口左上角（旧实现是虚拟屏幕左上角，两者差一个窗口原点）
            _logicalOrigin = new Point(this.Left, this.Top);
            _logicalCenter = new Point(logicalCenter.X - _logicalOrigin.X, logicalCenter.Y - _logicalOrigin.Y);

            // ---------- 4. 菜单落位 ----------
            // 菜单元素尺寸 = 2 * VisualRadius，所以左上角 = 中心 - 半径。
            Point menuTopLeft = new Point(
                _logicalCenter.X - menuRadius,
                _logicalCenter.Y - menuRadius
            );

            // 以菜单中心为缩放原点，让弹出动画从鼠标位置展开
            _menuScale = new ScaleTransform(0.6, 0.6, menuRadius, menuRadius);
            menu.RenderTransform = _menuScale;
            menu.Opacity = 0;

            System.Windows.Controls.Canvas.SetLeft(menu, menuTopLeft.X);
            System.Windows.Controls.Canvas.SetTop(menu, menuTopLeft.Y);
            OverlayCanvas.Children.Add(menu);
            _currentMenu = menu;

            // 菜单控件自己不参与命中测试：高亮完全由覆盖窗口按屏幕坐标统一更新，
            // 菜单只负责把高亮画成对应形状。若让它可命中，指针压在菜单图形上时
            // 事件会被它吃掉，窗口内 MouseMove 这条兜底路径就会在菜单范围内失效。
            menu.IsHitTestVisible = false;

            // ---------- 5. 抓输入 ----------
            // ⚠️ 不再 Activate()/Focus()：覆盖层一旦抢到前台，目标应用就失焦 ——
            // 既破坏用户的操作上下文，也会让需要"前台关系"的窗口消息
            // （例如 PostMessage(WM_SYSCOMMAND, SC_CLOSE)）被系统丢弃。
            // 鼠标输入靠 Mouse.Capture（底层是 SetCapture，不要求窗口是前台）。
            if (!CaptureInput())
            {
                // 兜底：极少数情况下非激活窗口拿不到捕获。功能优先，退回激活。
                App.Log("Mouse capture failed on non-activated overlay, falling back to Activate()");
                try
                {
                    this.Activate();
                    this.Focus();
                }
                catch (Exception ex)
                {
                    App.Log($"Activate fallback failed: {ex.Message}");
                }
                CaptureInput();
            }

            PlayShowAnimation();

            App.LogVerbose($"Menu shown: pos=({screenPosition.X},{screenPosition.Y}) " +
                           $"radius={menuRadius:0.#} window={this.Width:0.#}x{this.Height:0.#} scale={scale:0.##}");
        }

        private bool CaptureInput()
        {
            try
            {
                Mouse.Capture(OverlayCanvas);
            }
            catch (Exception ex)
            {
                App.Log($"Mouse.Capture failed: {ex.Message}");
            }
            return Mouse.Captured != null;
        }

        private void PlayShowAnimation()
        {
            if (_menuScale == null || _currentMenu == null) return;

            try
            {
                var easing = new CubicEase { EasingMode = EasingMode.EaseOut };

                var scaleAnimX = new DoubleAnimation(0.6, 1.0, ShowDuration) { EasingFunction = easing };
                var scaleAnimY = new DoubleAnimation(0.6, 1.0, ShowDuration) { EasingFunction = easing };
                var fadeAnim = new DoubleAnimation(0, 1, ShowDuration) { EasingFunction = easing };

                _menuScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnimX);
                _menuScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnimY);
                _currentMenu.BeginAnimation(OpacityProperty, fadeAnim);
            }
            catch (Exception ex)
            {
                App.Log($"PlayShowAnimation error: {ex.Message}");
                // 动画失败不影响功能，直接设为最终状态
                if (_menuScale != null)
                {
                    _menuScale.ScaleX = 1.0;
                    _menuScale.ScaleY = 1.0;
                }
                if (_currentMenu != null)
                {
                    _currentMenu.Opacity = 1;
                }
            }
        }

        // ==================== 高亮（唯一入口） ====================

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (_currentMenu == null) return;

            // e.GetPosition(OverlayCanvas) 给的是 **Canvas 坐标**（原点 = 窗口左上角），
            // 与 UpdateHighlightFromScreen 那条钩子路径最终得到的坐标是**同一个坐标系**，
            // 所以这里可以安全地走同一个入口。
            UpdateHighlight(e.GetPosition(OverlayCanvas));
        }

        /// <summary>
        /// 用屏幕坐标（物理像素）更新高亮。供全局鼠标钩子推送调用。
        /// </summary>
        public void UpdateHighlightFromScreen(Point screenPos)
        {
            if (_currentMenu == null || !this.IsVisible) return;
            UpdateHighlight(ScreenToCanvas(screenPos));
        }

        /// <summary>
        /// 屏幕物理像素 → Canvas 逻辑坐标。
        /// Canvas 原点是本窗口左上角，与屏幕坐标差一个 _logicalOrigin。
        /// </summary>
        private Point ScreenToCanvas(Point physical)
        {
            Point logical = PhysicalToLogical(physical);
            return new Point(logical.X - _logicalOrigin.X, logical.Y - _logicalOrigin.Y);
        }

        /// <summary>
        /// 高亮更新的**唯一入口**：不管坐标从哪条路径来，都先在这里换算成菜单自身坐标再判定。
        /// </summary>
        private void UpdateHighlight(Point canvasPos)
        {
            if (_currentMenu == null) return;

            // 用菜单自报的真实半尺寸；菜单在 Canvas 中的左上角与它基于同一基准。
            double menuRadius = _currentMenu.VisualRadius;
            if (menuRadius <= 0) return;

            ApplyHighlight(CanvasToMenu(canvasPos, MenuCenterInCanvas(menuRadius), menuRadius));
        }

        /// <summary>
        /// 菜单中心在 Canvas 中的位置。
        ///
        /// **不要改回读 `_logicalCenter` 字段**：那是 ShowAt 里推导出来的中间量，
        /// 这里直接读菜单控件在 Canvas 中的**实际布局位置**，由它加半径得到中心 ——
        /// 与菜单真正画在哪里永远一致，不受任何换算影响。
        /// </summary>
        private Point MenuCenterInCanvas(double menuRadius)
        {
            double left = System.Windows.Controls.Canvas.GetLeft(_currentMenu);
            double top = System.Windows.Controls.Canvas.GetTop(_currentMenu);

            if (double.IsNaN(left) || double.IsNaN(top))
            {
                // 布局尚未应用（极早期调用）：退回 ShowAt 里算好的中心值
                return _logicalCenter;
            }

            return new Point(left + menuRadius, top + menuRadius);
        }

        /// <summary>
        /// Canvas 逻辑坐标 → 菜单自身坐标（判定唯一接受的坐标系）。
        /// 做成静态纯函数，便于 <c>Tools/MenuProbe</c> 回归这颗坐标换算。
        /// </summary>
        public static Point CanvasToMenu(Point canvasPos, Point menuCenterInCanvas, double menuRadius)
        {
            return new Point(
                canvasPos.X - menuCenterInCanvas.X + menuRadius,
                canvasPos.Y - menuCenterInCanvas.Y + menuRadius
            );
        }

        private void ApplyHighlight(Point menuPos)
        {
            // 判定统一在 RadialMenu 里（四种样式同一份），这里只管把结果落到画面上
            var position = _currentMenu.GetSelectedItem(menuPos);

            if (position != _highlightedPosition)
            {
                _highlightedPosition = position;
                if (position.HasValue)
                {
                    App.LogVerbose($"Highlighting sector: {position.Value}");
                    _currentMenu.HighlightItem(position.Value);
                }
                else
                {
                    App.LogVerbose("Clearing highlight");
                    _currentMenu.ClearHighlight();
                }
            }

            // 诊断：把「喂进判定的坐标 + 菜单中心 + 算出的扇区」成对记下来
            if (App.DiagnosticHighlightLogging)
            {
                Point center = MenuCenterInCanvas(_currentMenu.VisualRadius);
                App.LogVerbose($"[DIAG] menuPos=({menuPos.X:0.#},{menuPos.Y:0.#}) " +
                               $"center=({center.X:0.#},{center.Y:0.#}) " +
                               $"radius={_currentMenu.VisualRadius:0.#} " +
                               $"-> {(position.HasValue ? position.Value.ToString() : "null")}");
            }
        }

        private void OnLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // 左键点击取消：走淡出动画，动作本身不需要等它
            Cancel();
        }

        /// <summary>
        /// 取消本次手势（左键）。两条输入路径都收敛到这里：
        ///   ① 窗口内的 PreviewMouseLeftButtonDown（捕获生效时）；
        ///   ② 全局鼠标钩子推送的 LeftButtonDown（不依赖捕获，始终可用）。
        /// 因此本方法必须可重入 —— 一次左键可能同时触发两条路径。
        /// </summary>
        public void Cancel()
        {
            if (_hidden) return;
            HideAnimated();
        }

        // ==================== 执行动作 ====================

        public void ExecuteAction()
        {
            // 先保存要执行的动作
            WindowAction? actionToExecute = null;
            if (_highlightedPosition.HasValue && _config.ActionMapping.TryGetValue(_highlightedPosition.Value, out var action))
            {
                actionToExecute = action;
            }

            // ⚠️ 隐藏必须是**立即完成**的，不能等动画：
            //    旧实现在这里 `tcs.Task.Wait(200)` 同步等淡出完成，而淡出动画的
            //    Completed 回调恰恰要靠被 Wait 堵住的 UI 线程来投递 ——
            //    这是一处自我死锁，必然等满 200ms 才继续，且当时钩子线程正同步
            //    等 UI 线程，于是每次松手中键都冻结鼠标 200ms 以上。
            HideNow();

            if (actionToExecute.HasValue)
            {
                App.LogVerbose($"Executing action: {actionToExecute.Value}");
                ActionSelected?.Invoke(actionToExecute.Value);
            }
            else
            {
                App.LogVerbose("No action to execute (no highlighted sector)");
            }
        }

        /// <summary>
        /// 立即隐藏（无动画）。用于"选中动作"这条路径 —— 动作要尽快执行，
        /// 而且窗口必须先消失，避免它挡住动作作用的目标。
        /// </summary>
        private void HideNow()
        {
            try
            {
                OverlayCanvas.IsHitTestVisible = false;
                OverlayCanvas.BeginAnimation(OpacityProperty, null);
                OverlayCanvas.Opacity = 1;

                if (Mouse.Captured == OverlayCanvas)
                {
                    Mouse.Capture(null);
                }
            }
            catch (Exception ex)
            {
                App.Log($"HideNow error: {ex.Message}");
            }
            finally
            {
                _hidden = true;
                try
                {
                    Hide();
                }
                catch (Exception ex)
                {
                    App.Log($"Hide() failed: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// 带淡出动画的隐藏（用于左键取消）。动画完成后再收尾，异步，不阻塞任何线程。
        /// </summary>
        private void HideAnimated()
        {
            if (_hidden) return;

            if (!this.IsVisible)
            {
                ForceCleanup();
                return;
            }

            try
            {
                OverlayCanvas.IsHitTestVisible = false;
                if (Mouse.Captured == OverlayCanvas)
                {
                    Mouse.Capture(null);
                }

                var fadeOut = new DoubleAnimation(OverlayCanvas.Opacity, 0, HideDuration);
                fadeOut.Completed += (s, e) => CompleteHide();
                OverlayCanvas.BeginAnimation(OpacityProperty, fadeOut);

                // 兜底：窗口若在动画期间被隐藏，Completed 可能永远不来。
                // 用一次性 DispatcherTimer 收尾 —— 绝不在这里 Wait。
                StartHideWatchdog();
            }
            catch (Exception ex)
            {
                App.Log($"HideAnimated error: {ex.Message}");
                CompleteHide();
            }
        }

        /// <summary>
        /// 淡出看门狗。整个窗口复用一个实例（旧实现每次 new，正常完成时会空跑一次再自停）。
        /// </summary>
        private void StartHideWatchdog()
        {
            if (_hideWatchdog == null)
            {
                _hideWatchdog = new DispatcherTimer(DispatcherPriority.Normal, this.Dispatcher)
                {
                    Interval = HideDuration.TimeSpan + TimeSpan.FromMilliseconds(60)
                };
                _hideWatchdog.Tick += (s, e) =>
                {
                    _hideWatchdog.Stop();
                    CompleteHide();
                };
            }

            _hideWatchdog.Stop();
            _hideWatchdog.Start();
        }

        private void StopHideWatchdog()
        {
            try
            {
                _hideWatchdog?.Stop();
            }
            catch { }
        }

        private void CompleteHide()
        {
            if (_hidden) return;
            _hidden = true;

            try
            {
                OverlayCanvas.BeginAnimation(OpacityProperty, null);
                OverlayCanvas.Opacity = 1;
            }
            catch { }

            try
            {
                Hide();
            }
            catch (Exception ex)
            {
                App.Log($"Hide() failed: {ex.Message}");
            }
        }

        /// <summary>
        /// 兜底清理：释放捕获、清空画布、隐藏窗口。用于展示失败或状态异常时收尾，
        /// 保证不会残留一个"可见 + 捕获鼠标"的透明窗口。
        /// </summary>
        public void ForceCleanup()
        {
            try
            {
                if (Mouse.Captured == OverlayCanvas)
                {
                    Mouse.Capture(null);
                }
            }
            catch { }

            try
            {
                OverlayCanvas.BeginAnimation(OpacityProperty, null);
                OverlayCanvas.Opacity = 1;
                OverlayCanvas.IsHitTestVisible = true;
                OverlayCanvas.Children.Clear();
            }
            catch { }

            _currentMenu = null;
            _menuScale = null;
            _highlightedPosition = null;
            _hidden = true;

            try
            {
                Hide();
            }
            catch { }
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);

            try
            {
                if (Mouse.Captured == OverlayCanvas) Mouse.Capture(null);
            }
            catch { }

            OverlayCanvas.Children.Clear();
            _currentMenu = null;
            _menuScale = null;
            _highlightedPosition = null;
            App.LogVerbose("MenuOverlayWindow closed and cleaned up");
        }
    }
}

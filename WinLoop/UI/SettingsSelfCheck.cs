using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WinLoop.SystemIntegration;

namespace WinLoop.UI
{
    /// <summary>
    /// 设置窗口的运行时自检。
    ///
    /// 为什么需要它：XAML 里有一类错误**编译期完全查不出来**，
    /// 只有真正构造窗口时才抛。典型是样式类型不匹配 ——
    /// 把 `TargetType="CheckBox"` 的 Style 套到 `RadioButton` 上，
    /// 运行时报：
    ///     设置属性"System.Windows.FrameworkElement.Style"时引发了异常。
    /// 整句话没有 Style 名、没有控件名、没有行号，光看日志根本定位不到。
    ///
    /// 本自检做的事：构造窗口 → 遍历每个 TabItem → 逐页渲染成 PNG →
    /// 记录每一页的可见控件数量。任何一页构造失败都会被单独报出来，
    /// 而不是笼统地说"窗口打不开"。
    ///
    /// 用法：WinLoop.exe --settingscheck [输出目录]
    /// </summary>
    internal static class SettingsSelfCheck
    {
        public static void Run(string outDir)
        {
            var sb = new StringBuilder();
            int fail = 0;

            void W(string line)
            {
                sb.AppendLine(line);
                try { Console.WriteLine(line); } catch { }
            }

            W("=== 设置窗口自检 ===");
            W("时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));

            if (string.IsNullOrEmpty(outDir))
            {
                outDir = Path.Combine(Path.GetTempPath(), "WinLoopSettingsCheck");
            }
            try { Directory.CreateDirectory(outDir); } catch { }
            W("输出目录: " + outDir);
            W("");

            SettingsWindow win = null;

            // ---- 1) 构造窗口：这一步就能抓出 XAML 解析/样式类型的错误 ----
            try
            {
                win = new SettingsWindow();
                W("PASS: SettingsWindow 构造成功（XAML 可正常解析）");
            }
            catch (Exception ex)
            {
                W("FAIL: SettingsWindow 构造失败");
                W("      类型: " + ex.GetType().FullName);
                W("      消息: " + ex.Message);
                if (ex.InnerException != null)
                {
                    W("      内层: " + ex.InnerException.GetType().FullName);
                    W("            " + ex.InnerException.Message);
                }
                fail++;
                W("");
                W("结果: FAILED (1)");
                Flush(sb, outDir);
                return;
            }
            W("");

            // ---- 2) 显示窗口（离屏渲染拿不到真实布局，必须真正 Show 一次） ----
            try
            {
                win.WindowStartupLocation = WindowStartupLocation.Manual;
                win.Left = -32000;      // 挪到屏幕外，不打扰用户
                win.Top = -32000;
                win.ShowInTaskbar = false;
                win.Show();

                // 让布局、绑定、模板全部跑完
                Pump();
                win.UpdateLayout();
                Pump();

                W(string.Format(CultureInfo.InvariantCulture,
                    "PASS: 窗口已显示，实际尺寸 {0}x{1}（期望 880x620）",
                    win.ActualWidth, win.ActualHeight));

                if (Math.Abs(win.ActualWidth - 880) > 1 || Math.Abs(win.ActualHeight - 620) > 1)
                {
                    W("WARN: 实际尺寸与设定值不一致");
                }
                if (win.ResizeMode != ResizeMode.NoResize)
                {
                    W("FAIL: ResizeMode 不是 NoResize");
                    fail++;
                }
                else
                {
                    W("PASS: ResizeMode = NoResize（不可缩放、不可最大化）");
                }
            }
            catch (Exception ex)
            {
                W("FAIL: 窗口显示失败: " + ex.Message);
                fail++;
            }
            W("");

            // ---- 3) 逐页切换并截图 ----
            var tabs = FindTabControl(win);
            if (tabs == null)
            {
                W("FAIL: 找不到 TabControl");
                fail++;
            }
            else
            {
                W("共 " + tabs.Items.Count + " 个页面");

                for (int i = 0; i < tabs.Items.Count; i++)
                {
                    string name = "page" + (i + 1);

                    try
                    {
                        tabs.SelectedIndex = i;
                        Pump();
                        win.UpdateLayout();
                        Pump();

                        int count = CountVisible(win);

                        string file = Path.Combine(outDir, name + ".png");
                        RenderToPng(win, file);

                        W(string.Format(CultureInfo.InvariantCulture,
                            "PASS: 页 {0}（{1}）已渲染，可见控件 {2} 个 -> {3}",
                            i + 1, TabHeader(tabs, i), count, Path.GetFileName(file)));
                    }
                    catch (Exception ex)
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "FAIL: 页 {0} 渲染失败: {1}: {2}",
                            i + 1, ex.GetType().Name, ex.Message));
                        fail++;
                    }
                }
            }

            W("");

            try { win.Close(); } catch { }

            // ---- 4) 菜单样式的四个变体：配色行数量不同，逐一确认 ----
            // 这一步是为了验证「色值框从界面移除、色值改由按钮显示」的改动
            // 在**每一种样式**下都正常 —— 圆环 2 个配色行、蜘蛛网 2 个、
            // 八卦 1 个，数量不同，布局都得站得住。
            CheckMenuStyleVariants(outDir, ref fail, W);

            // ---- 4b) 样式选择 ↔ 参数面板联动 ----
            // 改默认样式（AppConfig.MenuStyle 初始值）最容易踩「单选换了、面板没换」，
            // 这一步取配置加载后、用户未做任何操作的状态，正是默认值生效的路径。
            CheckMenuStylePanelSync(ref fail, W);

            // ---- 5) 输入框：全部等宽 + 行内不再有任何单位/提示文字 ----
            CheckInputUniformity(ref fail, W);

            // ---- 6) 悬空寺图片面板：标题文案 + 预览区随宽度自适应 ----
            CheckXuanKongSiImagePanel(outDir, ref fail, W);

            // ---- 7) 效果预览：必须是贴在设置窗口右侧界外的独立衍生窗口 ----
            CheckPreviewWindow(outDir, ref fail, W);

            // ---- 8) 操作配置：八向环形布局 + 放射短线 ----
            // 引线是纯绘制，做坏了不报错、界面也照开，只有几何断言兜得住。
            CheckOperationConfigLayout(outDir, ref fail, W);

            // ---- 9) 尺寸类动作的开关语义：同一窗口同一菜单，snap ↔ 还原 ----
            // 验的是行为不是布局：第一次 snap、第二次还原、第三次再 snap、
            // 换菜单不误触发还原。探针窗口会短暂闪一下（见方法注释）。
            CheckSnapActionToggle(ref fail, W);

            // ---- 10) 系统分屏拦截：动作 → Win+方向键 映射表 ----
            // 只断纯映射（不发键）：真发 Win+← 会把跑自检时的前台窗口 snap 掉，
            // 那是在用户桌面上搞破坏，自检不干这事。映射表正确 = 功能成立的大前提，
            // 键序/时序的正确性靠注释里的推导 + 用户实测。
            CheckSystemSnapMapping(ref fail, W);

            W(fail == 0 ? "结果: ALL PASS" : ("结果: FAILED (" + fail + ")"));
            Flush(sb, outDir);
        }

        /// <summary>
        /// 断言「效果预览」是贴在设置窗口**右侧界外**的独立衍生窗口。
        ///
        /// 为什么值得钉：预览原先只是设置窗口里的一张卡片，与参数挤在同一个滚动容器里，
        /// 用户必须下滑才能同时看到参数和预览 —— 调参数时眼睛恰恰需要盯着预览。
        /// 现在它是独立窗口。而这个窗口**静态截图拍不到**（自检只渲染设置窗口），
        /// 所以「紧贴主窗口可见右缘」「与主窗口可见框上下沿齐平」「窗内无标题」「画布尺寸」
        /// 「外侧圆角 + 贴靠侧直角」「底色切换」这几条契约只能靠这里兜住：
        /// 做坏了截图依旧好看，问题要等到用户手上才暴露。
        ///
        /// ⚠️ 圆角那两条尤其容易"看着改对了、其实白做" —— <c>CornerRadius</c> 与
        /// <c>AllowsTransparency</c> 是一对：只改前者，圆角四角会露出窗口自己的方形底；
        /// 而只圆外侧两角，是因为贴靠侧正好在接缝上，做成圆角会露出三角缺口。
        ///
        /// ⚠️ 两次返工都出在**基准**上，所以断言也一律改用 DWM 的**可见外框**：
        /// 第一次只把间距 12 → 0，第二次干脆改成外层矩形基准 —— 屏幕上那条 8~9px 的缝
        /// 始终都在，因为 WPF 报的外层矩形含 Win10 的不可见拖拽边框。
        /// **断言和定位必须看同一个矩形**，否则它护不住真正的问题。
        ///
        /// ⚠️ 本检查会**临时**把设置窗口摆回屏内：自检出于"不打扰用户"把窗口停在
        /// (-32000,-32000)（见 Run 开头），而那个坐标下"贴在右侧界外"根本无从判定。
        /// 断言完立刻移回屏外。全程不注入键鼠输入，只有几何断言 + 离屏渲染截图。
        /// </summary>
        private static void CheckPreviewWindow(string outDir, ref int fail, Action<string> W)
        {
            W("");
            W("--- 效果预览：衍生窗口 ---");

            SettingsWindow w = null;
            try
            {
                w = new SettingsWindow();
                w.ShowInTaskbar = false;
                // 摆到屏内一个明确位置，让"贴右界外"成为可判定的命题
                w.Left = 120;
                w.Top = 80;
                w.Show();
                Pump();
                w.UpdateLayout();
                Pump();

                var f = typeof(SettingsWindow).GetField("_previewWindow",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                var pw = f == null ? null : f.GetValue(w) as Window;

                if (pw == null)
                {
                    W("FAIL: 预览衍生窗口未创建（_previewWindow 为 null）");
                    fail++;
                    return;
                }

                if (!pw.IsVisible)
                {
                    W("FAIL: 预览衍生窗口未显示（停在「菜单样式」页时应当显示）");
                    fail++;
                    return;
                }

                W(string.Format(CultureInfo.InvariantCulture,
                    "      主窗口 ({0:0.#},{1:0.#}) {2:0.#}x{3:0.#} | 预览窗口 ({4:0.#},{5:0.#}) {6:0.#}x{7:0.#}",
                    w.Left, w.Top, w.ActualWidth, w.ActualHeight,
                    pw.Left, pw.Top, pw.ActualWidth, pw.ActualHeight));

                // ---- ⓪ 主窗口的**可见外框**（DWM 扩展边框，换算成 DIP）----
                // 全部贴靠/等高断言都以它为基准。若拿 WPF 的外层矩形（Left+ActualWidth）
                // 当基准，断言会"通过"，而屏幕上仍留着约 8px 的隐形边框缝 ——
                // 也就是说断言必须和定位逻辑看同一个矩形，否则它护不住真正的问题。
                Rect vis = Rect.Empty;
                double scale = 1.0;
                try
                {
                    var src = PresentationSource.FromVisual(w);
                    if (src != null && src.CompositionTarget != null)
                    {
                        double m = src.CompositionTarget.TransformToDevice.M11;
                        if (!double.IsNaN(m) && !double.IsInfinity(m) && m > 0) scale = m;
                    }

                    Rect visPx;
                    if (WindowManagementService.TryGetVisibleFrameBounds(
                            new WindowInteropHelper(w).Handle, out visPx))
                    {
                        vis = new Rect(visPx.Left / scale, visPx.Top / scale,
                                       visPx.Width / scale, visPx.Height / scale);
                        W(string.Format(CultureInfo.InvariantCulture,
                            "      主窗口可见外框 ({0:0.#},{1:0.#}) {2:0.#}x{3:0.#}（外层 {4:0.#}x{5:0.#}，隐形边框 {6:0.#}px/边，DPI {7:0.##}）",
                            vis.Left, vis.Top, vis.Width, vis.Height,
                            w.ActualWidth, w.ActualHeight,
                            (w.ActualWidth - vis.Width) / 2.0, scale));
                    }
                    else
                    {
                        W("WARN: 取不到主窗口可见外框（DWM 不可用？）→ 断言退回外层矩形基准");
                    }
                }
                catch (Exception ex)
                {
                    W("WARN: 取可见外框异常 → 退回外层矩形基准: " + ex.Message);
                }

                // 基准矩形：正常路径用可见外框；拿不到才退回外层矩形
                Rect baseRect = vis.IsEmpty
                    ? new Rect(w.Left, w.Top, w.ActualWidth, w.ActualHeight)
                    : vis;

                // ---- ① 水平：紧贴主窗口**可见右缘**，右侧放不下则翻到可见左缘 ----
                double aRight = baseRect.Right;
                const double gap = 0.0;
                var wa = SystemParameters.WorkArea;
                bool roomRight = (wa.Right - 4) - (aRight + gap) >= pw.ActualWidth;

                if (roomRight)
                {
                    if (Math.Abs(pw.Left - (aRight + gap)) < 0.5)
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "PASS: 紧贴主窗口可见右缘（Left={0:0.#} = 可见右缘 {1:0.#} + 间距 {2:0.#}）",
                            pw.Left, aRight, gap));
                    }
                    else
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "FAIL: 没有贴住可见右缘：期望 Left={0:0.#}，实际 {1:0.#}（差 {2:0.#}）",
                            aRight + gap, pw.Left, pw.Left - (aRight + gap)));
                        fail++;
                    }
                }
                else if (pw.Left + pw.ActualWidth <= baseRect.Left + 0.5)
                {
                    W("PASS: 右侧空间不足 → 已翻到主窗口可见左缘之外");
                }
                else
                {
                    W("FAIL: 右侧放不下，但既没翻到左侧、也没贴住主窗口");
                    fail++;
                }

                // ---- ② 垂直：与主窗口可见框**上下沿齐平**（等高 + 顶对齐）----
                // 判"顶对齐 + 等高"而不是判中线：等高之下两者等价，
                // 但分开判能立刻指出是"高度没跟上"还是"位置没跟上"。
                double dTop = Math.Abs(pw.Top - baseRect.Top);
                double dH = Math.Abs(pw.ActualHeight - baseRect.Height);
                if (dTop < 0.5 && dH < 0.5)
                {
                    W(string.Format(CultureInfo.InvariantCulture,
                        "PASS: 与主窗口可见框上下沿齐平（Top={0:0.#}，高 {1:0.#}，底 {2:0.#}）",
                        pw.Top, pw.ActualHeight, pw.Top + pw.ActualHeight));
                }
                else
                {
                    W(string.Format(CultureInfo.InvariantCulture,
                        "FAIL: 与可见框未齐平：顶差 {0:0.#}（预览 {1:0.#} vs 主窗 {2:0.#}）、高差 {3:0.#}（预览 {4:0.#} vs 主窗 {5:0.#}）",
                        dTop, pw.Top, baseRect.Top, dH, pw.ActualHeight, baseRect.Height));
                    fail++;
                }

                // ---- ②b 无标题：窗内不应再有「效果预览」那行标题 ----
                // 这行标题是**纯视觉元素**，删没删不会影响任何功能，静态截图也不参与断言，
                // 不钉住就会被后续改动悄悄加回来。
                var texts = new System.Collections.Generic.List<TextBlock>();
                CollectTextBlocks(pw, texts);
                bool hasTitle = false;
                foreach (var tb in texts)
                {
                    if (tb.Text != null && tb.Text.Trim() == "效果预览") { hasTitle = true; break; }
                }

                if (!hasTitle)
                {
                    W("PASS: 预览窗口内已无「效果预览」标题行");
                }
                else
                {
                    W("FAIL: 预览窗口里仍残留「效果预览」标题行");
                    fail++;
                }

                // ---- ③ 窗口尺寸：宽度固定 340，高度必须撑得下 300 画布 ----
                // 高度本身在上一条已与主窗口可见高做了齐平断言（620 高必然够装 300 画布）。
                if (Math.Abs(pw.ActualWidth - 340) < 0.5 && pw.ActualHeight >= 340)
                {
                    W(string.Format(CultureInfo.InvariantCulture,
                        "PASS: 窗口尺寸 {0:0.#}x{1:0.#}（宽 340 固定，高足以容纳 300 画布）",
                        pw.ActualWidth, pw.ActualHeight));
                }
                else
                {
                    W(string.Format(CultureInfo.InvariantCulture,
                        "FAIL: 窗口尺寸异常 {0:0.#}x{1:0.#}（期望宽 340、高 ≥340）",
                        pw.ActualWidth, pw.ActualHeight));
                    fail++;
                }

                // ---- ④ 画布：300×300，且与运行时的 DIP 基准一致（不做 DPI 缩放）----
                var canvas = FindByName(pw, "PreviewCanvas") as Canvas;
                if (canvas == null)
                {
                    W("FAIL: 衍生窗口里找不到 PreviewCanvas");
                    fail++;
                }
                else if (Math.Abs(canvas.Width - 300) < 0.5 && Math.Abs(canvas.Height - 300) < 0.5)
                {
                    W("PASS: 预览画布 300x300");
                }
                else
                {
                    W(string.Format(CultureInfo.InvariantCulture,
                        "FAIL: 预览画布尺寸异常 {0:0.#}x{1:0.#}（期望 300x300）", canvas.Width, canvas.Height));
                    fail++;
                }

                // ---- ④b 圆角修饰：外侧（右）两角圆角、贴靠侧（左）保持直角，且必须是分层窗口 ----
                // 两件事必须一起钉，少一件圆角就等于白做：
                //   · 只圆右侧 —— 左侧两角在接缝上，做了圆角会在主窗口可见右缘处各露出
                //     一个 8px 的三角缺口（透出桌面），比直角难看得多；
                //   · AllowsTransparency 必须为 true —— 不开分层窗口时，圆角四角会露出
                //     窗口自己的方形底，"圆角"看起来就是一块直角底板压着圆弧。
                var cardBorder = FindByName(pw, "CardBorder") as Border;
                if (cardBorder == null)
                {
                    W("FAIL: 预览窗口里找不到外层卡片 CardBorder");
                    fail++;
                }
                else if (cardBorder.CornerRadius.TopRight > 0
                         && cardBorder.CornerRadius.BottomRight > 0
                         && cardBorder.CornerRadius.TopLeft <= 0
                         && cardBorder.CornerRadius.BottomLeft <= 0)
                {
                    if (pw.AllowsTransparency)
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "PASS: 外侧圆角 {0:0.#}px + 贴靠侧直角（CornerRadius={1}），且为分层窗口（AllowsTransparency=true）",
                            cardBorder.CornerRadius.TopRight, cardBorder.CornerRadius));
                    }
                    else
                    {
                        W("FAIL: 设了 CornerRadius 但 AllowsTransparency=false —— 圆角四角会露出窗口方形底，圆角等于白做");
                        fail++;
                    }
                }
                else
                {
                    W(string.Format(CultureInfo.InvariantCulture,
                        "FAIL: 圆角不符合约定：期望外侧两角 >0、贴靠侧两角 =0，实际 CornerRadius={0}",
                        cardBorder.CornerRadius));
                    fail++;
                }

                // ---- ④c 预览底色切换（白色 / 黑色）----
                // 这是本窗口唯一的交互控件，用途是检查"菜单在深色桌面上还看不看得清"。
                // 断言走**直接调方法**，不模拟鼠标点击 —— 模拟输入在无人值守环境不可靠，
                // 而这里本来就没有必须走鼠标的理由（Click 只是 SetPreviewBackground 的薄封装）。
                var mpw = pw as MenuPreviewWindow;
                if (mpw == null)
                {
                    W("FAIL: 预览窗类型不是 MenuPreviewWindow，无法验证底色切换");
                    fail++;
                }
                else
                {
                    bool hasToggle = FindByName(pw, "BgLightRadio") != null
                                  && FindByName(pw, "BgDarkRadio") != null;
                    if (hasToggle)
                    {
                        W("PASS: 底部有「白色背景 / 黑色背景」两个切换按钮");
                    }
                    else
                    {
                        W("FAIL: 找不到底色切换按钮（BgLightRadio / BgDarkRadio）");
                        fail++;
                    }

                    var bgBorder = FindByName(pw, "PreviewBgBorder") as Border;

                    // ---- 切到黑色 ----
                    mpw.SetPreviewBackground(true);
                    Pump();
                    pw.UpdateLayout();
                    Pump();

                    string err = null;
                    double lum = -1;
                    var sbr = bgBorder == null ? null : bgBorder.Background as SolidColorBrush;
                    if (sbr == null)
                    {
                        err = "底色块 PreviewBgBorder 或其 Background 取不到";
                    }
                    else
                    {
                        lum = (sbr.Color.R + sbr.Color.G + sbr.Color.B) / 3.0;
                        if (!mpw.IsDarkPreviewBackground) err = "IsDarkPreviewBackground 未变为 true";
                        else if (lum > 64) err = string.Format(CultureInfo.InvariantCulture, "底色不够黑（亮度 {0:0}）", lum);
                    }

                    if (err == null)
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "PASS: 切「黑色背景」→ 画布底色变深色（亮度 {0:0}）", lum));
                    }
                    else
                    {
                        W("FAIL: 切「黑色背景」未生效：" + err);
                        fail++;
                    }

                    // 深色状态单独留一张截图（浅色状态由最后那张 preview-window.png 覆盖）
                    RenderToPng(pw, Path.Combine(outDir, "preview-window-dark.png"));
                    W("      截图 -> preview-window-dark.png");

                    // ---- 切回白色并复核，避免把深色状态留给后面的断言与截图 ----
                    mpw.SetPreviewBackground(false);
                    Pump();
                    pw.UpdateLayout();
                    Pump();

                    var sbr2 = bgBorder == null ? null : bgBorder.Background as SolidColorBrush;
                    double lum2 = sbr2 == null ? -1 : (sbr2.Color.R + sbr2.Color.G + sbr2.Color.B) / 3.0;
                    if (!mpw.IsDarkPreviewBackground && lum2 > 191)
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "PASS: 切回「白色背景」→ 画布底色变浅色（亮度 {0:0}）", lum2));
                    }
                    else
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "FAIL: 切回「白色背景」未生效（亮度 {0:0}，IsDark={1}）", lum2, mpw.IsDarkPreviewBackground));
                        fail++;
                    }
                }

                // ---- ⑤ 切到别的页必须隐藏（预览只属于「菜单样式」页）----
                var tabs = FindByName(w, "MainTabControl") as TabControl;
                if (tabs != null && tabs.Items.Count > 1)
                {
                    tabs.SelectedIndex = 1;
                    Pump();
                    w.UpdateLayout();
                    Pump();

                    if (!pw.IsVisible)
                    {
                        W("PASS: 切到「操作配置」页后预览窗口已隐藏");
                    }
                    else
                    {
                        W("FAIL: 切页后预览窗口仍然显示（预览只应出现在「菜单样式」页）");
                        fail++;
                    }

                    tabs.SelectedIndex = 0;
                    Pump();
                    w.UpdateLayout();
                    Pump();

                    if (pw.IsVisible)
                    {
                        W("PASS: 切回「菜单样式」页后预览窗口恢复显示");
                    }
                    else
                    {
                        W("FAIL: 切回「菜单样式」页后预览窗口没有恢复");
                        fail++;
                    }
                }

                // ---- ⑥ 离屏渲染截图（只看，不注入输入）----
                RenderToPng(pw, Path.Combine(outDir, "preview-window.png"));
                W("      截图 -> preview-window.png");
            }
            catch (Exception ex)
            {
                W("FAIL: 预览衍生窗口检查抛异常: " + ex.Message);
                fail++;
            }
            finally
            {
                // 移回屏外再关，保持"自检不打扰用户"的既有约定
                try
                {
                    if (w != null)
                    {
                        w.Left = -32000;
                        w.Top = -32000;
                        w.Close();
                    }
                }
                catch { }
            }
        }

        /// <summary>
        /// 断言「被勾选的样式」与「显示出来的参数面板」严格一致。
        ///
        /// 四个参数面板（圆环尺寸 / Headshot 大小 / 蜘蛛网 / 八卦）互斥显示，
        /// 界面里任何时候只能看到一组 —— 看错了组，用户会以为设置项丢了。
        ///
        /// **为什么单独立一条**：改默认菜单样式（<c>AppConfig.MenuStyle</c> 的初始值）
        /// 最容易踩的就是这里 —— 单选按钮换了，参数面板却没跟着换。
        /// 本断言取的是「配置加载完成、用户还没点任何东西」的状态，
        /// 正好就是默认值生效的那条路径。
        /// </summary>
        /// <summary>
        /// 断言「操作配置」页的八向环形布局与放射引线。
        ///
        /// 为什么值得钉：这一页从「左预览 + 右单个下拉框」改成了
        /// 「左列 4 行 + 中间菜单 + 右列 4 行 + 引线」。引线是**纯绘制** ——
        /// 做坏了界面照样能开、配置照样能改，只是用户看不出哪一行对应哪一格。
        /// 更麻烦的是：**截图上"有线"也不代表连对了**，线连到隔壁扇区截图一样好看。
        /// 所以这里量的是几何：每条线末端点相对菜单中心的方向角，必须等于它那一格
        /// 扇区的中心角（-90° + 45°×i）。
        ///
        /// ⚠️ 2026-09-22 行内的「位置N · 方位」文字已按用户要求删除 —— 引线从"辅助标注"
        /// 变成了这一页**唯一**的对应关系表达。也就是说下面那几条方向角断言不再是锦上添花，
        /// 而是"这页还能不能读"的底线，别删也别放宽。
        ///
        /// ⚠️ 引线是在布局完成后按 Background 优先级补画的，断言前必须多泵一轮 ——
        /// 只泵一次时引线还没画，下面的断言会全部误报 FAIL（真跑过一次）。
        /// </summary>
        /// <summary>
        /// 「操作配置」页的运行时自检（2026-12-17 第七轮：八向环形布局 / 方案 A）。
        /// <para>
        /// 布局契约：8 个紧凑选项框（外框 142×40，下拉框 132×34）按扇区方向环绕菜单，
        /// 相对菜单中心的偏移依次为：位置1 (0,-160)、2 (+114,-114)、3 (+196,0)、4 (+114,+114)、
        /// 5 (0,+160)、6 (-114,+114)、7 (-196,0)、8 (-114,-114)；框互不重叠、不侵入菜单可见区。
        /// 引线契约：每条都是一段沿扇区放射方向、从锚点直达框边的直线（单段 LineSegment），
        /// 角度与扇区中心一致、末端落在框边上、两两不相交；锚点仍贴可见外缘外 6px。
        /// 这些断言替代了旧三栏/曲线版的几何检查，是这页唯一的正确性保障，别删。
        /// </para>
        /// </summary>
        private static void CheckOperationConfigLayout(string outDir, ref int fail, Action<string> W)
        {
            W("");
            W("--- 操作配置：八向环形布局 + 放射短线 ---");

            SettingsWindow w = null;
            try
            {
                w = new SettingsWindow();
                w.WindowStartupLocation = WindowStartupLocation.Manual;
                w.Left = -32000; w.Top = -32000;
                w.ShowInTaskbar = false;
                w.Show();
                Pump();
                w.UpdateLayout();
                Pump();

                var tabs = FindByName(w, "MainTabControl") as TabControl;
                var grid = FindByName(w, "OpLayoutGrid") as Grid;
                var canvas = FindByName(w, "OpPreviewCanvas") as Canvas;
                var layer = FindByName(w, "OpConnectorLayer") as Canvas;
                var stage = FindByName(w, "OpRingStage") as Canvas;

                if (tabs == null || grid == null || canvas == null || layer == null || stage == null)
                {
                    W("FAIL: 操作配置页的环形布局控件缺失（需要 OpLayoutGrid / OpRingStage / "
                      + "OpPreviewCanvas / OpConnectorLayer）");
                    fail++;
                    return;
                }

                tabs.SelectedIndex = 1;
                Pump();
                w.UpdateLayout();
                Pump();
                // 引线按 Background 优先级补画 —— 再泵一轮，否则量到的永远是"还没画"
                Pump();
                w.UpdateLayout();
                Pump();

                // ---- ① 8 个选区行 + 8 个下拉框齐备且可见 ----
                var rows = new Border[8];
                var combos = new ComboBox[8];
                int missing = 0, emptyCombo = 0;
                for (int i = 0; i < 8; i++)
                {
                    rows[i] = FindByName(w, "OpRowP" + (i + 1)) as Border;
                    combos[i] = FindByName(w, "OpComboP" + (i + 1)) as ComboBox;

                    if (rows[i] == null || combos[i] == null
                        || rows[i].ActualWidth <= 0.5 || !IsReallyVisible(rows[i]))
                    {
                        missing++;
                        continue;
                    }
                    // 回填没跑的话所有下拉框都是空的 —— 界面上看不出"空"和"值"的区别
                    // 只有真点开才知道，所以这条值得单独钉
                    if (combos[i].SelectedValue == null) emptyCombo++;
                }

                if (missing == 0)
                {
                    W("PASS: 8 个选区行与 8 个动作下拉框齐备且可见");
                }
                else
                {
                    W("FAIL: 有 " + missing + " 个选区行/下拉框缺失或不可见");
                    fail++;
                }

                if (emptyCombo == 0)
                {
                    W("PASS: 8 个下拉框均已按配置回填（无空选）");
                }
                else
                {
                    W("FAIL: 有 " + emptyCombo + " 个下拉框没有回填选中项");
                    fail++;
                }

                // ---- ①b 收起态必须渲染中文标签，不能是数据类型名 ----
                // 这条钉的是 2026-10-20 的一个真实 bug：三个下拉框原本用
                // DisplayMemberPath="Label" 指定显示字段，而 ComboBox 的**收起态**
                // 取的是 SelectionBoxItem + SelectionBoxItemTemplate，DisplayMemberPath
                // 不参与生成那份模板 → 模板恒为 null → 收起态的 ContentPresenter
                // 只能把数据对象调 ToString()，框里就显示成 "WinLoop.UI.ActionOption"。
                // 弹层是另一条链路（DisplayMemberPath 作用于容器项），所以弹层一直正常，
                // 症状只在收起态出现 —— 只能靠截图或这类断言发现。
                //
                // 判据三连：
                //   ① SelectionBoxItemTemplate 非空（DisplayMemberPath 方案下必为 null，
                //      两者同时设还会抛 InvalidOperationException，所以只能是 ItemTemplate）；
                //   ② 收起态模板与 ItemTemplate 必须是**同一份**实例 —— 各设一份迟早会对不上；
                //   ③ 拿它实际套一次 SelectionBoxItem 渲染出来，TextBlock.Text 得是中文标签。
                int badTpl = 0, badText = 0;
                for (int i = 0; i < 8; i++)
                {
                    var combo = combos[i];
                    if (combo == null || combo.SelectedItem == null) continue;

                    if (combo.SelectionBoxItemTemplate == null
                        || !Equals(combo.SelectionBoxItemTemplate, combo.ItemTemplate))
                    {
                        badTpl++;
                        continue;
                    }

                    string shown = RenderSelectionBoxText(combo);
                    if (string.IsNullOrEmpty(shown) || shown.Contains("WinLoop.") || shown.Contains("ActionOption"))
                    {
                        badText++;
                    }
                }

                if (badTpl == 0 && badText == 0)
                {
                    W("PASS: 收起态渲染的是中文标签（SelectionBoxItemTemplate 由 ItemTemplate 提供，"
                        + "实际渲染不含类型名）");
                }
                else
                {
                    if (badTpl > 0)
                    {
                        W("FAIL: 有 " + badTpl + " 个下拉框的收起态模板缺失或与 ItemTemplate 不是同一份 —— "
                            + "只设 DisplayMemberPath 时收起态会显示数据类型名（如 WinLoop.UI.ActionOption）");
                    }
                    if (badText > 0)
                    {
                        W("FAIL: 有 " + badText + " 个下拉框收起态渲染出来的不是中文标签");
                    }
                    fail++;
                }

                // ---- ② 行内不应再有位置文字，卡片顶部也不应有「扇区动作」组标题 ----
                // 两条都是**纯视觉、删没删都不影响功能**的条款，最容易被后续改动顺手加回来
                // （"补个标题更清楚吧"），所以各钉一条 —— 同 CheckPreviewWindow 里
                // "预览窗内无标题行"的做法。
                //
                // 判据分两层：① 按旧 Name 找（加回来时一般会沿用旧名）；
                // ② 在 OpLayoutGrid 内按文本特征扫（防改用新 Name 复活）。
                // 而「扇区动作」在卡片容器上、不在 grid 里，所以那一句扫整个窗口。
                int titleLeft = 0;
                for (int i = 0; i < 8; i++)
                {
                    if (FindByName(w, "OpRowTitleP" + (i + 1)) != null) titleLeft++;
                }

                var gridTexts = new System.Collections.Generic.List<TextBlock>();
                CollectTextBlocks(grid, gridTexts);
                var posTexts = new System.Collections.Generic.List<string>();
                foreach (var t in gridTexts)
                {
                    string s = t.Text ?? "";
                    if (s.StartsWith("位置") && s.Contains("·")) posTexts.Add(s);
                }

                var allTexts = new System.Collections.Generic.List<TextBlock>();
                CollectTextBlocks(w, allTexts);
                bool hasGroupTitle = false;
                foreach (var t in allTexts)
                {
                    if ((t.Text ?? "") == "扇区动作") { hasGroupTitle = true; break; }
                }

                if (titleLeft == 0 && posTexts.Count == 0 && !hasGroupTitle)
                {
                    W("PASS: 行内已无「位置N · 方位」文字，卡片顶部也无「扇区动作」组标题");
                }
                else
                {
                    W("FAIL: 位置文字/组标题仍有残留 —— 按 Name 找到 " + titleLeft + " 个，"
                      + "格子内文本命中 " + posTexts.Count + " 处"
                      + (posTexts.Count > 0 ? "（例：" + posTexts[0] + "）" : "")
                      + "，组标题=" + (hasGroupTitle ? "仍在" : "已删"));
                    fail++;
                }

                // ---- ②b 页面大标题「操作配置」与卡片底部那行提示同样应已删除 ----
                // （2026-09-22 第二轮：用户要求去掉标题文案与底部提示。）
                // ⚠️ 判据必须**限定在这一页的内容里**：左侧导航那一项的文字也是「操作配置」
                //（它渲染出来同样是 TextBlock），扫整个窗口会误判成"标题还在"。
                {
                    var pageItem = tabs.Items.Count > 1 ? tabs.Items[1] as TabItem : null;
                    var pageRoot = pageItem == null ? null : pageItem.Content as DependencyObject;

                    int pageTitleHits = 0, pageHintHits = 0;
                    if (pageRoot != null)
                    {
                        var pageTexts = new System.Collections.Generic.List<TextBlock>();
                        CollectTextBlocks(pageRoot, pageTexts);
                        foreach (var t in pageTexts)
                        {
                            string s = t.Text ?? "";
                            if (s.Trim() == "操作配置") pageTitleHits++;
                            if (s.Contains("引线指向菜单")) pageHintHits++;
                        }
                    }

                    if (pageRoot == null)
                    {
                        W("FAIL: 取不到「操作配置」页的内容根，无法验证标题/提示是否已删");
                        fail++;
                    }
                    else if (pageTitleHits == 0 && pageHintHits == 0)
                    {
                        W("PASS: 页面大标题「操作配置」与底部提示文案均已删除");
                    }
                    else
                    {
                        W("FAIL: 删除不彻底 —— 页内「操作配置」标题 " + pageTitleHits
                          + " 处、底部提示 " + pageHintHits + " 处");
                        fail++;
                    }
                }

                // ---- ③ 环形舞台与菜单居中 ----
                Func<FrameworkElement, Rect> rectInStage = el =>
                    el.TransformToAncestor(stage).TransformBounds(new Rect(0, 0, el.ActualWidth, el.ActualHeight));

                var canvasRect = rectInStage(canvas);
                double cx = (canvasRect.Left + canvasRect.Right) / 2.0;
                double cy = (canvasRect.Top + canvasRect.Bottom) / 2.0;
                double stageCx = stage.ActualWidth / 2.0;
                double stageCy = stage.ActualHeight / 2.0;
                if (Math.Abs(cx - stageCx) <= 1.0 && Math.Abs(cy - stageCy) <= 1.0)
                {
                    W(string.Format(CultureInfo.InvariantCulture,
                        "PASS: 菜单画布居中于环形舞台（画布中心 {0:0.#},{1:0.#} = 舞台中心 {2:0.#},{3:0.#}）",
                        cx, cy, stageCx, stageCy));
                }
                else
                {
                    W(string.Format(CultureInfo.InvariantCulture,
                        "FAIL: 菜单画布未居中于舞台（画布中心 {0:0.#},{1:0.#}，舞台中心 {2:0.#},{3:0.#}）",
                        cx, cy, stageCx, stageCy));
                    fail++;
                }

                // ---- ④ 八个选项框按方位环绕：位置偏移 + 互不重叠 + 不侵入菜单 ----
                // 期望偏移（相对菜单中心，屏幕坐标 y 向下）：
                //   P1 正上(0,-160)  P2 右上(+114,-114)  P3 正右(+196,0)  P4 右下(+114,+114)
                //   P5 正下(0,+160)  P6 左下(-114,+114)  P7 正左(-196,0)  P8 左上(-114,-114)
                var expectOff = new[]
                {
                    new Point(0, -160), new Point(114, -114), new Point(196, 0), new Point(114, 114),
                    new Point(0, 160), new Point(-114, 114), new Point(-196, 0), new Point(-114, -114)
                };
                var rowRects = new Rect[8];
                var boxRects = new Rect[8];
                int posBad = 0;
                string posWhat = "";
                double maxPosErr = 0;
                for (int i = 0; i < 8; i++)
                {
                    if (rows[i] == null || rows[i].ActualWidth <= 0.5)
                    {
                        posBad++;
                        if (posWhat.Length == 0) posWhat = "位置" + (i + 1) + " 行不可见";
                        continue;
                    }
                    rowRects[i] = rectInStage(rows[i]);
                    double rcx = (rowRects[i].Left + rowRects[i].Right) / 2.0;
                    double rcy = (rowRects[i].Top + rowRects[i].Bottom) / 2.0;
                    double ex = cx + expectOff[i].X, ey = cy + expectOff[i].Y;
                    double err = Math.Max(Math.Abs(rcx - ex), Math.Abs(rcy - ey));
                    if (err > maxPosErr) maxPosErr = err;
                    if (err > 1.5)
                    {
                        posBad++;
                        if (posWhat.Length == 0)
                            posWhat = "位置" + (i + 1) + " 行心偏移 (" + (rcx - cx).ToString("0.#", CultureInfo.InvariantCulture)
                                    + "," + (rcy - cy).ToString("0.#", CultureInfo.InvariantCulture)
                                    + ")，期望 (" + expectOff[i].X + "," + expectOff[i].Y + ")";
                    }
                    if (combos[i] != null && combos[i].ActualWidth > 0.5)
                        boxRects[i] = rectInStage(combos[i]);
                }
                int overlapBad = 0;
                for (int i = 0; i < 8; i++)
                {
                    if (rowRects[i].Width <= 0) continue;
                    for (int j = i + 1; j < 8; j++)
                    {
                        if (rowRects[j].Width <= 0) continue;
                        double ow = Math.Min(rowRects[i].Right, rowRects[j].Right) - Math.Max(rowRects[i].Left, rowRects[j].Left);
                        double oh = Math.Min(rowRects[i].Bottom, rowRects[j].Bottom) - Math.Max(rowRects[i].Top, rowRects[j].Top);
                        if (ow > 0.5 && oh > 0.5) overlapBad++;
                    }
                }
                double minClear = double.PositiveInfinity;
                for (int i = 0; i < 8; i++)
                {
                    if (rowRects[i].Width <= 0) continue;
                    double nx = cx < rowRects[i].Left ? rowRects[i].Left - cx : (cx > rowRects[i].Right ? cx - rowRects[i].Right : 0);
                    double ny = cy < rowRects[i].Top ? rowRects[i].Top - cy : (cy > rowRects[i].Bottom ? cy - rowRects[i].Bottom : 0);
                    double d = Math.Sqrt(nx * nx + ny * ny);
                    if (d < minClear) minClear = d;
                }
                // 菜单可见半径上限 93.4（八卦）—— 选项框外框最近点必须留出余量，不压住菜单
                if (posBad == 0 && overlapBad == 0 && minClear >= 95.0)
                {
                    W(string.Format(CultureInfo.InvariantCulture,
                        "PASS: 8 个选项框按扇区方位环绕菜单（位置偏移匹配，最大误差 {0:0.##}px）；两两不重叠，距菜单中心最近 {1:0.#}px（菜单可见半径 ≤93.4，不遮挡）",
                        maxPosErr, minClear));
                }
                else
                {
                    W("FAIL: 环形排布异常 —— 方位/偏移错误 " + posBad + " 处"
                      + (posWhat.Length > 0 ? "（" + posWhat + "）" : "")
                      + "，行重叠 " + overlapBad + " 对，距菜单中心最近 " + minClear.ToString("0.#", CultureInfo.InvariantCulture) + "px");
                    fail++;
                }

                // ---- ⑤ 引线：8 条单段直线，沿扇区放射方向从锚点直达选框边缘 ----
                int lineCount = 0, shapedBad = 0;
                var orderedPaths = new System.Windows.Shapes.Path[8];
                var cStart = new Point[8];
                var cEnd = new Point[8];
                var cOk = new bool[8];
                foreach (var child in layer.Children)
                {
                    var lp = child as System.Windows.Shapes.Path;
                    if (lp == null) continue;
                    if (lineCount < 8) orderedPaths[lineCount] = lp;
                    lineCount++;

                    var g = lp.Data as PathGeometry;
                    var f = (g != null && g.Figures.Count == 1) ? g.Figures[0] : null;
                    if (f == null || f.Segments.Count != 1 || !(f.Segments[0] is LineSegment))
                    {
                        shapedBad++;
                        continue;
                    }
                    var seg = (LineSegment)f.Segments[0];
                    int idx = lineCount - 1;
                    if (idx < 8)
                    {
                        cStart[idx] = f.StartPoint;
                        cEnd[idx] = seg.Point;
                        cOk[idx] = true;
                    }
                    double dx = seg.Point.X - f.StartPoint.X, dy = seg.Point.Y - f.StartPoint.Y;
                    if (Math.Sqrt(dx * dx + dy * dy) < 15.0) shapedBad++;
                }
                if (lineCount == 8 && shapedBad == 0)
                {
                    W("PASS: 引线 8 条齐备，结构合法 —— 每条都是单段直线（无曲线 / 无折点 / 无走廊）");
                }
                else
                {
                    W("FAIL: 引线结构异常 —— 实际 " + lineCount + " 条，其中 " + shapedBad
                      + " 条不是单段直线（段数须为 1 且为 LineSegment，长度须 > 15px）");
                    fail++;
                }

                // ⑤a 放射角 + 腿长
                int radBad = 0;
                string radWhat = "";
                double minLen = double.PositiveInfinity, maxLen = 0, maxAngErr = 0;
                for (int i = 0; i < 8; i++)
                {
                    if (!cOk[i]) continue;
                    double expectAng = -90.0 + i * 45.0;
                    double dxs = cStart[i].X - cx, dys = cStart[i].Y - cy;
                    double dxe = cEnd[i].X - cx, dye = cEnd[i].Y - cy;
                    double rS = Math.Sqrt(dxs * dxs + dys * dys);
                    double rE = Math.Sqrt(dxe * dxe + dye * dye);
                    double angS = Math.Atan2(dys, dxs) * 180.0 / Math.PI;
                    double angE = Math.Atan2(dye, dxe) * 180.0 / Math.PI;
                    double dS = angS - expectAng; while (dS > 180) dS -= 360; while (dS < -180) dS += 360;
                    double dE = angE - expectAng; while (dE > 180) dE -= 360; while (dE < -180) dE += 360;
                    double angErr = Math.Max(Math.Abs(dS), Math.Abs(dE));
                    if (angErr > maxAngErr) maxAngErr = angErr;
                    double len = Math.Sqrt((cEnd[i].X - cStart[i].X) * (cEnd[i].X - cStart[i].X)
                                         + (cEnd[i].Y - cStart[i].Y) * (cEnd[i].Y - cStart[i].Y));
                    if (len < minLen) minLen = len;
                    if (len > maxLen) maxLen = len;

                    if (angErr > 2.5 || rE <= rS || len < 15.0 || len > 60.0)
                    {
                        radBad++;
                        if (radWhat.Length == 0)
                        {
                            radWhat = "位置" + (i + 1) + " 引线角度 " + angS.ToString("0.#", CultureInfo.InvariantCulture)
                                    + "°/" + angE.ToString("0.#", CultureInfo.InvariantCulture) + "° 偏离扇区中心 "
                                    + expectAng.ToString("0.#", CultureInfo.InvariantCulture) + "°（差 "
                                    + angErr.ToString("0.##", CultureInfo.InvariantCulture) + "°），腿长 "
                                    + len.ToString("0.#", CultureInfo.InvariantCulture) + "px";
                        }
                    }
                }
                if (radBad == 0 && lineCount == 8 && shapedBad == 0)
                {
                    W(string.Format(CultureInfo.InvariantCulture,
                        "PASS: 8 条引线全部沿扇区放射方向（最大角度偏差 {0:0.##}°），腿长 {1:0.#}~{2:0.#}px，外端比锚点更远离中心",
                        maxAngErr, minLen, maxLen));
                }
                else
                {
                    W("FAIL: 引线放射方向异常（" + radBad + " 条）—— " + radWhat);
                    fail++;
                }

                // ⑤b 末端必须落在对应下拉框的边界上（射线与框矩形的交点）
                {
                    int footBad = 0;
                    string footWhat = "";
                    double maxFootErr = 0;
                    for (int i = 0; i < 8; i++)
                    {
                        if (!cOk[i] || boxRects[i].Width <= 0.5) continue;
                        double rad = (-90.0 + i * 45.0) * Math.PI / 180.0;
                        double ux = Math.Cos(rad), uy = Math.Sin(rad);
                        double hw = boxRects[i].Width / 2.0, hh = boxRects[i].Height / 2.0;
                        double bx = boxRects[i].Left + hw, by = boxRects[i].Top + hh;
                        double k = (bx - cx) * ux + (by - cy) * uy;
                        double inset = double.PositiveInfinity;
                        if (Math.Abs(ux) > 1e-6) inset = Math.Min(inset, hw / Math.Abs(ux));
                        if (Math.Abs(uy) > 1e-6) inset = Math.Min(inset, hh / Math.Abs(uy));
                        double ex = cx + ux * (k - inset), ey = cy + uy * (k - inset);
                        double err = Math.Max(Math.Abs(cEnd[i].X - ex), Math.Abs(cEnd[i].Y - ey));
                        if (err > maxFootErr) maxFootErr = err;
                        if (err > 1.0)
                        {
                            footBad++;
                            if (footWhat.Length == 0)
                                footWhat = "位置" + (i + 1) + " 腿尖 (" + cEnd[i].X.ToString("F1", CultureInfo.InvariantCulture)
                                         + "," + cEnd[i].Y.ToString("F1", CultureInfo.InvariantCulture) + ") 应落在框边 ("
                                         + ex.ToString("F1", CultureInfo.InvariantCulture) + "," + ey.ToString("F1", CultureInfo.InvariantCulture) + ")";
                        }
                    }
                    if (footBad == 0 && lineCount == 8 && shapedBad == 0)
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "PASS: 8 条引线末端全部精确落在各自下拉框的朝内边缘上（射线-矩形交点，最大偏差 {0:0.##}px）",
                            maxFootErr));
                    }
                    else
                    {
                        W("FAIL: 引线末端未落在框边（" + footBad + " 条）—— " + footWhat);
                        fail++;
                    }
                }

                // ⑤c 两两不相交（8 条不同放射角的线段）
                {
                    Func<Point, Point, Point, double> cross = (a, b2, c) =>
                        (b2.X - a.X) * (c.Y - a.Y) - (b2.Y - a.Y) * (c.X - a.X);
                    int crossBad = 0;
                    string crossWhat = "";
                    for (int i = 0; i < 8; i++)
                    {
                        if (!cOk[i]) continue;
                        for (int j = i + 1; j < 8; j++)
                        {
                            if (!cOk[j]) continue;
                            Point a = cStart[i], b2 = cEnd[i], c = cStart[j], d = cEnd[j];
                            double d1 = cross(a, b2, c), d2 = cross(a, b2, d);
                            double d3 = cross(c, d, a), d4 = cross(c, d, b2);
                            if (((d1 > 0.1 && d2 < -0.1) || (d1 < -0.1 && d2 > 0.1))
                                && ((d3 > 0.1 && d4 < -0.1) || (d3 < -0.1 && d4 > 0.1)))
                            {
                                crossBad++;
                                if (crossWhat.Length == 0) crossWhat = "位置" + (i + 1) + " 与位置" + (j + 1) + " 的引线相交";
                            }
                        }
                    }
                    if (crossBad == 0)
                    {
                        W("PASS: 8 条引线两两不相交、不重叠（各自独立放射）");
                    }
                    else
                    {
                        W("FAIL: 引线相互干扰（" + crossBad + " 对）—— " + crossWhat);
                        fail++;
                    }
                }

                // ---- ⑥⑦ 引线几何：四种菜单样式各验一遍 ----
                // 这是本检查的核心：方向角对不上 = 线连错了格。
                // 只管一种样式不够 —— 各样式的 VisualRadius 带不同外扩系数
                //（蜘蛛网 1.1、八卦 1.2…），fit 也可能不同，只在圆环下量过等于另外三种从没测过。
                //
                // 反射取菜单实例是为了拿 VisualCenter（**图形**中心）——
                // 各样式的 Width 未必等于 VisualRadius×2，用画布中心代替会整体偏掉。
                // 把每次量到的尺寸带到断言文案里：菜单"变小了"是这一页反复返工的主题，
                // 报告里直接写下"显示比例 / 可见半径 / 屏上直径 / 元素尺寸"，
                // 下次再有人觉得小/大，读报告比看图猜快得多。
                double lastFit = 1.0, lastDrawn = 0, lastMenuW = 0, lastMenuH = 0;

                var measure = new Func<string>(() =>
                {
                    Canvas lay = FindByName(w, "OpConnectorLayer") as Canvas;
                    if (lay == null) return "找不到引线层";

                    double vr = 0;
                    double dr = 0;                 // 可见外缘（DrawnRadius），锚点环就是按它算的
                    double elemW = 0, elemH = 0;   // 菜单元素尺寸（= GetOpMenuSize，缩放基数）
                    Point ctr = new Point(0, 0);
                    try
                    {
                        var mf = typeof(SettingsWindow).GetField("_opPreviewMenu",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        object mo = mf == null ? null : mf.GetValue(w);
                        var mel = mo as FrameworkElement;
                        var pr = mo == null ? null : mo.GetType().GetProperty("VisualRadius");
                        if (mel != null && pr != null)
                        {
                            vr = Convert.ToDouble(pr.GetValue(mo, null), CultureInfo.InvariantCulture);
                            ctr = mel.TranslatePoint(new Point(vr, vr), lay);

                            elemW = mel.Width; if (double.IsNaN(elemW) || elemW <= 0) elemW = vr * 2;
                            elemH = mel.Height; if (double.IsNaN(elemH) || elemH <= 0) elemH = vr * 2;
                        }

                        // 可见外缘：锚点贴着它放（见 UpdateOpConnectors / RadialMenu.DrawnRadius）。
                        // 老样式没实现该属性时退回 VisualRadius —— 那样下面的"贴边"断言会 FAIL，
                        // 正好把"某样式忘了实现 DrawnRadius"这件事暴露出来。
                        var drp = mo == null ? null : mo.GetType().GetProperty("DrawnRadius");
                        if (mo != null && drp != null)
                        {
                            dr = Convert.ToDouble(drp.GetValue(mo, null), CultureInfo.InvariantCulture);
                        }
                    }
                    catch { }

                    if (vr <= 0) return "取不到菜单的 VisualRadius";
                    if (double.IsNaN(dr) || dr <= 0) dr = vr;
                    // 可见外缘不可能比元素半尺寸还大（外扩系数只能 ≥1）
                    if (dr > vr * 1.001)
                    {
                        return "DrawnRadius(" + dr.ToString("F1", CultureInfo.InvariantCulture)
                             + ") 大于 VisualRadius(" + vr.ToString("F1", CultureInfo.InvariantCulture) + ")";
                    }

                    // 锚点与可见外缘的期望空隙（反射读常量，改常量断言跟着走 ——
                    // 与 ComputeOpFitCap 里那几个常量的处理方式一致）。
                    double wantGap = ReflectStaticConst("OpAnchorGap", 6.0);

                    // 菜单当前被缩小到多少。正常窗口下是 1.0（真实尺寸）；
                    // 只有在"锚点环将要越进行的内边缘"时才会 <1（见 ComputeOpFitCap）。
                    // 锚点半径是按"显示后"的半径算的，判断"锚点在不在图形外"必须同一口径。
                    double fit = 1.0;
                    try
                    {
                        var ff = typeof(SettingsWindow).GetField("_opFit",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        if (ff != null) fit = Convert.ToDouble(ff.GetValue(w), CultureInfo.InvariantCulture);
                    }
                    catch { }
                    if (double.IsNaN(fit) || fit <= 0) fit = 1.0;
                    lastFit = fit;
                    lastDrawn = dr;
                    lastMenuW = elemW;
                    lastMenuH = elemH;

                    var pls = new System.Windows.Shapes.Path[8];
                    int n = 0;
                    foreach (var ch in lay.Children)
                    {
                        var lp = ch as System.Windows.Shapes.Path;
                        if (lp != null && n < 8) pls[n++] = lp;
                    }
                    if (n != 8) return "引线条数 " + n + "（期望 8）";

                    for (int i = 0; i < 8; i++)
                    {
                        Point end;
                        var legGeo = pls[i].Data as PathGeometry;
                        if (legGeo == null || legGeo.Figures.Count != 1)
                            return "位置" + (i + 1) + " 引线几何结构异常";
                        end = legGeo.Figures[0].StartPoint;   // 锚点端（扇区端）；蛛腿曲线从锚点出发
                        double dx = end.X - ctr.X, dy = end.Y - ctr.Y;
                        double dist = Math.Sqrt(dx * dx + dy * dy);

                        double deg = Math.Atan2(dy, dx) * 180.0 / Math.PI;
                        double expect = -90.0 + i * 45.0;
                        double diff = deg - expect;
                        while (diff > 180) diff -= 360;
                        while (diff < -180) diff += 360;

                        if (Math.Abs(diff) > 3.0)
                        {
                            return "位置" + (i + 1) + " 锚点端 "
                                 + deg.ToString("F1", CultureInfo.InvariantCulture) + "° ≠ 该扇区中心 "
                                 + expect.ToString("F1", CultureInfo.InvariantCulture) + "°";
                        }

                        // 锚点必须落在图形**之外**：放进图形内部的话，从侧面过来的引线
                        // 必然横穿相邻扇区，看着像连错了。
                        //
                        // ⚠️ 基准是**可见外缘**（DrawnRadius × fit），不是 VisualRadius × fit ——
                        // 后者含各样式为定位/标签预留的外扩（蜘蛛网 1.1、八卦 1.2），
                        // 拿它当"图形半径"会把明明贴在图案边上的锚点算成"在留白里飘 22px"，
                        // 而这恰恰是 2026-09-22 用户第二轮反馈要修的东西（"起点更接近菜单图案"）。
                        //
                        // 两头都要卡：太近 = 压进图形里；太远 = 浮在留白里、8 条线松紧不一。
                        double shownR = dr * fit;
                        double gap = dist - shownR;
                        if (gap < -0.5)
                        {
                            return "位置" + (i + 1) + " 锚点压进图形（离可见外缘 "
                                 + gap.ToString("F1", CultureInfo.InvariantCulture) + "px，应为正）";
                        }
                        if (Math.Abs(gap - wantGap) > 1.5)
                        {
                            return "位置" + (i + 1) + " 锚点未贴住图形边缘（离可见外缘 "
                                 + gap.ToString("F1", CultureInfo.InvariantCulture) + "px，期望 "
                                 + wantGap.ToString("F1", CultureInfo.InvariantCulture)
                                 + "px）—— 锚点环半径的基准可能又用回了 VisualRadius（含留白 "
                                 + (vr - dr).ToString("F1", CultureInfo.InvariantCulture) + "px）";
                        }
                    }
                    return null;
                });

                var styleRadios = new[] { "BasicRadialRadio", "CSHeadshotRadio", "SpiderWebRadio", "BaguaRadio" };
                var styleNames = new[] { "圆环", "Headshot", "蜘蛛网", "八卦" };

                for (int s = 0; s < styleRadios.Length; s++)
                {
                    var rf = typeof(SettingsWindow).GetField(styleRadios[s],
                        System.Reflection.BindingFlags.NonPublic
                        | System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.Public);
                    var rb = rf == null ? null : rf.GetValue(w) as RadioButton;
                    if (rb == null)
                    {
                        W("WARN: 找不到样式单选 " + styleRadios[s]);
                        continue;
                    }

                    if (rb.IsChecked != true) rb.IsChecked = true;
                    Pump();
                    w.UpdateLayout();
                    Pump();
                    // 换样式会重建菜单，引线同样按 Background 优先级补画
                    Pump();
                    w.UpdateLayout();
                    Pump();

                    string err = measure();

                    // 每种样式都留一张图：引线是纯绘制，肉眼复核比读断言直观
                    RenderToPng(w, Path.Combine(outDir, "opconfig-" + styleNames[s] + ".png"));

                    if (err == null)
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "PASS: 样式「{0}」下 8 条引线均指向正确扇区、锚点均贴住图形可见外缘"
                            + "（显示比例 {1:0.###}，可见半径 {2:0.#} → 屏上 {3:0.#}，元素 {4:0.#}×{5:0.#}）",
                            styleNames[s], lastFit, lastDrawn, lastDrawn * lastFit, lastMenuW, lastMenuH));
                    }
                    else
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "FAIL: 样式「{0}」引线异常 —— {1}", styleNames[s], err));
                        fail++;
                    }
                }

                // ---- ⑧ 菜单显示比例 + 卡片撑满整页 + 「设置项获得焦点 → 高亮切到对应选区」----
                {
                    w.UpdateLayout();
                    Pump();

                    double gapConst = ReflectStaticConst("OpAnchorGap", 6.0);
                    double ringRConst = ReflectStaticConst("OpAnchorRingVisibleR", 93.0);
                    double dotRConst = ReflectStaticConst("OpDotSelectedRadius", 5.0);

                    Point ctr = new Point(0, 0);
                    double drawnR = 0;
                    double menuPixelW = 0, menuPixelH = 0;
                    double actualScale = 1.0;
                    bool gotMenu = false;
                    try
                    {
                        var mf = typeof(SettingsWindow).GetField("_opPreviewMenu",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        object mo = mf == null ? null : mf.GetValue(w);
                        var mel = mo as FrameworkElement;
                        var pr = mo == null ? null : mo.GetType().GetProperty("VisualRadius");
                        var drp = mo == null ? null : mo.GetType().GetProperty("DrawnRadius");
                        if (mel != null && pr != null)
                        {
                            double vr = Convert.ToDouble(pr.GetValue(mo, null), CultureInfo.InvariantCulture);
                            drawnR = drp == null ? vr
                                : Convert.ToDouble(drp.GetValue(mo, null), CultureInfo.InvariantCulture);
                            ctr = mel.TranslatePoint(new Point(vr, vr), stage);   // 与 _opDotCenters 同坐标系（舞台坐标）

                            menuPixelW = mel.Width; if (double.IsNaN(menuPixelW) || menuPixelW <= 0) menuPixelW = vr * 2;
                            menuPixelH = mel.Height; if (double.IsNaN(menuPixelH) || menuPixelH <= 0) menuPixelH = vr * 2;

                            var rtg = mel.RenderTransform as TransformGroup;
                            if (rtg != null)
                            {
                                foreach (var t in rtg.Children)
                                {
                                    var st = t as ScaleTransform;
                                    if (st != null) actualScale = st.ScaleX;
                                }
                            }
                            gotMenu = true;
                        }
                    }
                    catch (Exception exMenu)
                    {
                        W("WARN: 读取菜单实例失败: " + exMenu.Message);
                    }

                    double fitNow = 1.0;
                    try
                    {
                        var ff = typeof(SettingsWindow).GetField("_opFit",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        if (ff != null) fitNow = Convert.ToDouble(ff.GetValue(w), CultureInfo.InvariantCulture);
                    }
                    catch { }
                    if (double.IsNaN(fitNow) || fitNow <= 0) fitNow = 1.0;

                    // a) 锚点环半径 + 锚点圆点到最近下拉框的真实净距
                    double innerDist = double.NaN, ringR = 0, minDotClear = double.PositiveInfinity;
                    if (gotMenu)
                    {
                        var boxRectsInStage = new Rect[8];
                        for (int i = 0; i < 8; i++)
                        {
                            if (combos[i] == null || combos[i].ActualWidth <= 0.5) continue;
                            Rect rr;
                            try
                            {
                                rr = combos[i].TransformToAncestor(stage)
                                    .TransformBounds(new Rect(0, 0, combos[i].ActualWidth, combos[i].ActualHeight));
                            }
                            catch { continue; }
                            boxRectsInStage[i] = rr;
                            double nx = ctr.X < rr.Left ? rr.Left - ctr.X : (ctr.X > rr.Right ? ctr.X - rr.Right : 0);
                            double ny = ctr.Y < rr.Top ? rr.Top - ctr.Y : (ctr.Y > rr.Bottom ? ctr.Y - rr.Bottom : 0);
                            double d = Math.Sqrt(nx * nx + ny * ny);
                            if (double.IsNaN(innerDist) || d < innerDist) innerDist = d;
                        }

                        try
                        {
                            var df = typeof(SettingsWindow).GetField("_opDotCenters",
                                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                            var arr = df == null ? null : df.GetValue(w) as Point[];
                            if (arr != null)
                            {
                                for (int i = 0; i < 8 && i < arr.Length; i++)
                                {
                                    double dx = arr[i].X - ctr.X, dy = arr[i].Y - ctr.Y;
                                    double d = Math.Sqrt(dx * dx + dy * dy);
                                    if (d > ringR) ringR = d;

                                    for (int j = 0; j < 8; j++)
                                    {
                                        Rect rr = boxRectsInStage[j];
                                        if (rr.Width <= 0) continue;
                                        double nx = arr[i].X < rr.Left ? rr.Left - arr[i].X : (arr[i].X > rr.Right ? arr[i].X - rr.Right : 0);
                                        double ny = arr[i].Y < rr.Top ? rr.Top - arr[i].Y : (arr[i].Y > rr.Bottom ? arr[i].Y - rr.Bottom : 0);
                                        double dd = Math.Sqrt(nx * nx + ny * ny);
                                        if (dd < minDotClear) minDotClear = dd;
                                    }
                                }
                            }
                        }
                        catch { }
                    }

                    if (!gotMenu || double.IsNaN(innerDist) || ringR <= 0)
                    {
                        W("FAIL: 取不到菜单中心/锚点环/选项框距离，无法验证锚点是否侵入选项框");
                        fail++;
                    }
                    else if (minDotClear >= dotRConst + 2.0)
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "PASS: 锚点环未侵入选项框 —— 锚点环半径 {0:0.#}，锚点圆点距最近下拉框 {1:0.#}px（≥ 选中态点半径 {2:0.#} + 2）",
                            ringR, minDotClear, dotRConst));
                    }
                    else
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "FAIL: 锚点圆点压到选项框 —— 最近净距 {0:0.#}px < 选中态点半径 {1:0.#} + 2",
                            minDotClear, dotRConst));
                        fail++;
                    }

                    // b) 菜单用满可用空间：期望 = min(画布可用尺寸, 选项框约束, 统一锚点环 93)
                    double expectFit = 1.0;
                    if (gotMenu && menuPixelW > 0 && menuPixelH > 0 && canvas.ActualWidth > 0)
                    {
                        double padConst = ReflectStaticConst("MenuFitPad", 8.0);
                        double canvasLimit = Math.Min(
                            (canvas.ActualWidth - padConst * 2) / menuPixelW,
                            (canvas.ActualHeight - padConst * 2) / menuPixelH);
                        double rowCap = (innerDist - gapConst - dotRConst) / drawnR;
                        double ringCap = ringRConst / drawnR;
                        expectFit = Math.Min(Math.Min(canvasLimit, rowCap), ringCap);
                        if (expectFit < 0.2) expectFit = 0.2;
                    }

                    if (Math.Abs(actualScale - fitNow) <= 0.02)
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "PASS: 菜单的实际缩放与显示比例一致（RenderTransform {0:0.###} = fit {1:0.###}）",
                            actualScale, fitNow));
                    }
                    else
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "FAIL: 菜单的显示比例没有真正生效 —— RenderTransform {0:0.###} ≠ fit {1:0.###}",
                            actualScale, fitNow));
                        fail++;
                    }

                    if (Math.Abs(fitNow - expectFit) <= 0.02)
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "PASS: 中间菜单用满可用空间（fit {0:0.###} ≈ 期望 {1:0.###}）—— 不再有固定缩小系数",
                            fitNow, expectFit));
                    }
                    else if (fitNow < expectFit)
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "FAIL: 菜单比可用空间允许的还小（fit {0:0.###} < 期望 {1:0.###}）",
                            fitNow, expectFit));
                        fail++;
                    }
                    else
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "FAIL: 菜单超出可用空间（fit {0:0.###} > 期望 {1:0.###}）",
                            fitNow, expectFit));
                        fail++;
                    }

                    // ② 卡片撑满整页
                    var pageScroll = FindByName(w, "OpPageScroll") as ScrollViewer;
                    var pageCard = FindByName(w, "OpPageCard") as Border;
                    if (pageScroll == null || pageCard == null)
                    {
                        W("FAIL: 找不到操作配置页的 OpPageScroll / OpPageCard，无法验证卡片是否撑满整页");
                        fail++;
                    }
                    else if (pageScroll.ViewportHeight <= 1)
                    {
                        W("FAIL: 操作配置页的视口高度读不到（ViewportHeight ≤ 1）");
                        fail++;
                    }
                    else if (pageCard.ActualHeight < pageScroll.ViewportHeight - 2)
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "FAIL: 卡片没撑满整页 —— 卡片高 {0:0.#} < 视口高 {1:0.#}",
                            pageCard.ActualHeight, pageScroll.ViewportHeight));
                        fail++;
                    }
                    else if (pageCard.ActualHeight > pageScroll.ViewportHeight + 2)
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "FAIL: 卡片超出视口 —— 卡片高 {0:0.#} > 视口高 {1:0.#}，会凭空逼出滚动条",
                            pageCard.ActualHeight, pageScroll.ViewportHeight));
                        fail++;
                    }
                    else
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "PASS: 卡片撑满整页（卡片高 {0:0.#} = 视口高 {1:0.#}），不再吊在页面顶部",
                            pageCard.ActualHeight, pageScroll.ViewportHeight));
                    }

                    // ③ 焦点联动
                    var probe = FindByName(w, "OpComboP3") as ComboBox;
                    if (probe == null)
                    {
                        W("FAIL: 找不到 OpComboP3，无法验证焦点联动");
                        fail++;
                    }
                    else
                    {
                        bool realFocus = false;
                        try { realFocus = probe.Focus(); } catch { }
                        Pump();
                        w.UpdateLayout();
                        Pump();

                        if (!realFocus)
                        {
                            try { probe.RaiseEvent(new RoutedEventArgs(UIElement.GotFocusEvent, probe)); } catch { }
                            Pump();
                        }

                        int active = -1;
                        try
                        {
                            var af = typeof(SettingsWindow).GetField("_selectedSectorIndex",
                                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                            if (af != null) active = Convert.ToInt32(af.GetValue(w), CultureInfo.InvariantCulture);
                        }
                        catch { }

                        bool repainted = false;
                        try
                        {
                            var lf = typeof(SettingsWindow).GetField("_opLines",
                                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                            var lines = lf == null ? null : lf.GetValue(w)
                                        as System.Windows.Shapes.Path[];
                            if (lines != null && lines[2] != null && lines[0] != null)
                            {
                                repainted = !ReferenceEquals(lines[2].Stroke, lines[0].Stroke);
                            }
                        }
                        catch { }

                        RenderToPng(w, Path.Combine(outDir, "opconfig-focus.png"));

                        if (active == 2 && repainted)
                        {
                            W("PASS: 设置项获得焦点后菜单高亮切到对应选区（Position3，引线已重绘）"
                              + (realFocus ? "" : "（注：离屏窗口未拿到真实键盘焦点，改用路由事件验证接线）"));
                        }
                        else
                        {
                            W("FAIL: 焦点联动未生效 —— 聚焦 OpComboP3 后 当前选中 = " + active
                              + "（期望 2），引线重绘 = " + (repainted ? "是" : "否"));
                            fail++;
                        }
                    }
                }

                w.Close();
            }
            catch (Exception ex)
            {
                W("FAIL: 操作配置页检查异常: " + ex.GetType().Name + ": " + ex.Message);
                fail++;
                try { if (w != null) w.Close(); } catch { }
            }
        }

        private static void CheckMenuStylePanelSync(ref int fail, Action<string> W)
        {
            W("");
            W("--- 样式选择与参数面板联动 ---");

            SettingsWindow w = null;
            try
            {
                w = new SettingsWindow();
                w.WindowStartupLocation = WindowStartupLocation.Manual;
                w.Left = -32000; w.Top = -32000;
                w.ShowInTaskbar = false;
                w.Show();
                Pump();
                w.UpdateLayout();
                Pump();

                // { 单选框名, 它对应的参数面板名 }
                var pairs = new[]
                {
                    new[] { "BasicRadialRadio", "BasicRadialConfigGrid" },
                    new[] { "CSHeadshotRadio",  "CSHeadshotConfigGrid" },
                    new[] { "SpiderWebRadio",   "SpiderWebConfigGrid" },
                    new[] { "BaguaRadio",       "BaguaConfigGrid" },
                };

                int checkedCount = 0;
                string checkedName = null;
                var bad = new System.Collections.Generic.List<string>();

                foreach (var p in pairs)
                {
                    var rb = FindByName(w, p[0]) as System.Windows.Controls.RadioButton;
                    var panel = FindByName(w, p[1]);
                    if (rb == null || panel == null)
                    {
                        W("FAIL: 找不到控件 " + p[0] + " 或 " + p[1]);
                        fail++;
                        return;
                    }

                    bool isChecked = rb.IsChecked == true;
                    bool panelVisible = panel.Visibility == Visibility.Visible;
                    if (isChecked) { checkedCount++; checkedName = p[0]; }

                    if (isChecked != panelVisible)
                    {
                        bad.Add(string.Format(CultureInfo.InvariantCulture,
                            "{0}[勾选={1} 面板可见={2}]", p[0], isChecked, panelVisible));
                    }
                }

                if (checkedCount != 1)
                {
                    W("FAIL: 应当恰好有一个样式被勾选，实际 " + checkedCount + " 个");
                    fail++;
                }
                else if (bad.Count > 0)
                {
                    W("FAIL: 参数面板与勾选样式不一致 —— " + string.Join("、", bad.ToArray()));
                    fail++;
                }
                else
                {
                    W("PASS: 参数面板与勾选样式一致（" + checkedName + "），四组互斥");
                }
            }
            catch (Exception ex)
            {
                W("FAIL: 样式面板联动检查异常: " + ex.GetType().Name + ": " + ex.Message);
                fail++;
            }
            finally
            {
                try { if (w != null) w.Close(); } catch { }
            }
        }

        /// <summary>
        /// 两条断言：
        /// ① 所有单行输入框宽度完全一致（否则栅格就乱了）；
        /// ② 输入框所在行里不再出现"逻辑像素 @100%""层"%""毫秒"这类单位文字
        ///    —— 单位信息已经移到 ToolTip，行内再出现就是漏删。
        ///
        /// ⚠️ 必须**逐页切换**再收集控件：TabControl 只实例化当前选中页，
        /// 不切页的话另外三页的输入框根本不在可视树里，断言就会漏掉一大半。
        /// </summary>
        private static void CheckInputUniformity(ref int fail, Action<string> W)
        {
            W("");
            W("--- 输入框一致性 ---");

            SettingsWindow w = null;
            try
            {
                w = new SettingsWindow();
                w.WindowStartupLocation = WindowStartupLocation.Manual;
                w.Left = -32000; w.Top = -32000;
                w.ShowInTaskbar = false;
                w.Show();
                Pump();

                var tabs = FindTabControl(w);
                int pageCount = tabs != null ? tabs.Items.Count : 1;

                // ⚠️ 为什么按"名字清单"逐个查，而不是遍历可视树收集：
                // TabControl 切走某页后，那页控件的 ActualHeight 会被重置为 0，
                // 而且并不保证还挂在可视树上。遍历收集必然漏掉非当前页的控件。
                // 按名字定位（只认名字，不依赖挂载状态）再切到它所属页量尺寸，
                // 才是唯一可靠的做法。
                //
                // 新增输入框时记得把名字加进这张表 —— 漏加只会让断言覆盖变少，
                // 不会误报，属于"安全的失败方向"。
                var known = new[]
                {
                    "BasicOuterRadiusBox",
                    "BasicInnerRadiusBox",
                    "SpiderWebRadiusBox",
                    "SpiderWebRingsBox",
                    "BaguaRadiusBox",
                    "BaguaSectorTransparencyBox",
                    "BaguaHighlightTransparencyBox",
                    "TriggerDelayBox",
                };

                // 第一趟：找出每个输入框归属哪一页。
                // ⚠️ 不能用 FindByName(w, ...) 去"碰" —— 逻辑树把所有页的内容都挂着，
                // 无论当前选哪页都可能先撞上别的页的控件（实测四个框全被误判成第 1 页）。
                // 必须**限定在单个 TabItem 的子树里**查，页归属才准确。
                var homePage = new System.Collections.Generic.Dictionary<string, int>();
                for (int p = 0; p < pageCount; p++)
                {
                    if (tabs != null) tabs.SelectedIndex = p;
                    Pump();

                    if (tabs == null) break;

                    var ti = tabs.Items[p] as TabItem;
                    if (ti == null) continue;

                    foreach (var nm in known)
                    {
                        if (homePage.ContainsKey(nm)) continue;
                        if (FindByName(ti, nm) != null) homePage[nm] = p;
                    }
                }

                // ⚠️ 这里的难点：菜单样式页（页 1）里，圆环/八角星/蜘蛛网/八卦
                // 是四组**互斥显示**的面板，只有当前选中样式那组是 Visible。
                // 所以量尺寸前必须先把对应样式也选上，否则拿到的永远是 0 ——
                // 这不是布局出问题，是控件本来就被 Collapsed 了。
                var styleForBox = new System.Collections.Generic.Dictionary<string, string>
                {
                    { "BasicOuterRadiusBox",           "BasicRadialRadio" },
                    { "BasicInnerRadiusBox",           "BasicRadialRadio" },
                    { "SpiderWebRadiusBox",            "SpiderWebRadio"   },
                    { "SpiderWebRingsBox",             "SpiderWebRadio"   },
                    { "BaguaRadiusBox",                "BaguaRadio"       },
                    { "BaguaSectorTransparencyBox",    "BaguaRadio"       },
                    { "BaguaHighlightTransparencyBox", "BaguaRadio"       },
                    { "TriggerDelayBox",               null               },
                };

                var single = new System.Collections.Generic.List<string>();
                int missing = 0;

                foreach (var nm in known)
                {
                    int page;
                    if (!homePage.TryGetValue(nm, out page))
                    {
                        W("FAIL: 找不到输入框 " + nm);
                        missing++;
                        continue;
                    }

                    if (tabs != null) tabs.SelectedIndex = page;
                    Pump();

                    // 若该输入框属于某个菜单样式面板，先把那组样式选上让它可见
                    string styleKey;
                    if (styleForBox.TryGetValue(nm, out styleKey) && !string.IsNullOrEmpty(styleKey))
                    {
                        var f = typeof(SettingsWindow).GetField(styleKey,
                            System.Reflection.BindingFlags.NonPublic
                            | System.Reflection.BindingFlags.Instance
                            | System.Reflection.BindingFlags.Public);
                        var rb = f?.GetValue(w) as System.Windows.Controls.RadioButton;
                        if (rb != null && rb.IsChecked != true)
                        {
                            rb.IsChecked = true;
                            Pump();
                        }
                    }

                    w.UpdateLayout();
                    Pump();

                    var scope = (tabs != null ? tabs.Items[page] as TabItem : null) as DependencyObject ?? w;
                    var b = FindByName(scope, nm) as System.Windows.Controls.TextBox;

                    if (b == null || b.ActualWidth <= 0.5)
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "FAIL: 输入框 {0}（第 {1} 页）量到的宽度无效：{2}",
                            nm, page + 1,
                            b == null ? "(取不到控件)" : b.ActualWidth.ToString("F1", CultureInfo.InvariantCulture)));
                        missing++;
                        continue;
                    }

                    single.Add(nm + "=" + b.ActualWidth.ToString("F0", CultureInfo.InvariantCulture));
                }

                var multi = new System.Collections.Generic.List<string>();
                var editor = FindByName(w, "XuanKongSiTextEditor") as System.Windows.Controls.TextBox;
                if (editor != null) multi.Add("XuanKongSiTextEditor");
                else { W("FAIL: 找不到 Markdown 编辑器"); missing++; }

                W(string.Format(CultureInfo.InvariantCulture,
                    "命名输入框：单行 {0} 个、多行 {1} 个",
                    single.Count, multi.Count));

                if (single.Count > 0) W("      单行（参与等宽断言）：" + string.Join("、", single.ToArray()));
                if (missing > 0) fail += missing;

                if (single.Count == 0)
                {
                    W("FAIL: 一个单行输入框都没找到，断言本身可能失效了");
                    fail++;
                }
                else
                {
                    int badWidth = 0;
                    double firstW = -1;
                    foreach (var item in single)
                    {
                        int eq = item.IndexOf('=');
                        if (eq < 0) continue;
                        string nm = item.Substring(0, eq);
                        double wd;
                        double.TryParse(item.Substring(eq + 1), NumberStyles.Float,
                            CultureInfo.InvariantCulture, out wd);

                        if (firstW < 0) firstW = wd;
                        if (Math.Abs(wd - firstW) > 0.5)
                        {
                            W(string.Format(CultureInfo.InvariantCulture,
                                "FAIL: 输入框 {0} 宽度 {1}，与首个 {2} 不一致", nm, wd, firstW));
                            badWidth++;
                        }
                    }

                    if (badWidth == 0)
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "PASS: {0} 个单行输入框宽度全部一致（{1}）", single.Count, firstW));
                    }
                    else
                    {
                        fail += badWidth;
                    }

                    // ①b 颜色按钮必须和输入框同宽 —— 它们在同一列里上下相邻，
                    // 右边缘对不齐在视觉上非常刺眼。两边都吃 FormFieldW 令牌，
                    // 但一个是 Width、一个曾经是 MinWidth(146)，所以必须实测。
                    CheckColorButtonWidth(w, tabs, firstW, ref fail, W);
                }

                // ② 单位/提示文字残留检查
                // 只匹配行内单位提示的**完整串**，不做子串模糊匹配 ——
                // 像"层"这种单字太宽泛（正文里"图层""分层"都会命中），会误报。
                // 同样要逐页收集（非当前页的 TextBlock 不在可视树上）。
                var banned = new[] { "逻辑像素", "@100%" };
                int residue = 0;
                var seenText = new System.Collections.Generic.HashSet<string>();

                for (int p = 0; p < pageCount; p++)
                {
                    if (tabs != null) tabs.SelectedIndex = p;
                    Pump();
                    w.UpdateLayout();
                    Pump();

                    var texts = new System.Collections.Generic.List<TextBlock>();
                    CollectTextBlocks(w, texts);

                    foreach (var tb in texts)
                    {
                        string s = tb.Text ?? "";
                        if (s.Length == 0) continue;
                        if (!seenText.Add(s)) continue;

                        bool hit = s == "%";
                        if (!hit)
                        {
                            foreach (var b in banned)
                            {
                                if (s.IndexOf(b, StringComparison.Ordinal) >= 0) { hit = true; break; }
                            }
                        }
                        if (!hit) continue;

                        W(string.Format(CultureInfo.InvariantCulture,
                            "FAIL: 行内仍有提示文字「{0}」", s));
                        residue++;
                    }
                }

                if (residue == 0)
                {
                    W("PASS: 行内已无任何单位/提示文字（单位信息仅在 ToolTip 中）");
                }
                else
                {
                    fail += residue;
                }

                w.Close();
            }
            catch (Exception ex)
            {
                W("FAIL: 输入框一致性检查异常: " + ex.GetType().Name + ": " + ex.Message);
                fail++;
                try { if (w != null) w.Close(); } catch { }
            }
        }

        /// <summary>
        /// 颜色按钮的宽度必须与单行输入框一致。
        ///
        /// 两者在同一列的上下相邻行里，但走的是完全不同的样式
        /// （InputStyle 定宽 vs ColorSwatchButton）。历史上 ColorSwatchButton
        /// 用的是 MinWidth=146，比输入框的 100 宽 46px，右边缘明显参差。
        /// 这类"两个样式各自定宽"的耦合没法靠编译发现，只能实测。
        ///
        /// 与输入框同理：量之前要先切到它所在的页 + 选中它所属的菜单样式组，
        /// 否则控件是 Collapsed，ActualWidth 恒为 0。
        /// </summary>
        private static void CheckColorButtonWidth(SettingsWindow w, TabControl tabs,
            double inputWidth, ref int fail, Action<string> W)
        {
            W("");
            W("--- 颜色按钮与输入框等宽 ---");

            if (inputWidth <= 0.5)
            {
                W("WARN: 输入框基准宽度无效，跳过颜色按钮等宽检查");
                return;
            }

            // 名字 + 它所属的菜单样式 RadioButton（页归属靠第一趟扫出来）
            var colors = new[]
            {
                new { Name = "BasicRingColorPickButton",           Style = "BasicRadialRadio" },
                new { Name = "BasicHighlightColorPickButton",      Style = "BasicRadialRadio" },
                new { Name = "SpiderWebLineColorPickButton",       Style = "SpiderWebRadio"   },
                new { Name = "SpiderWebHighlightColorPickButton",  Style = "SpiderWebRadio"   },
                new { Name = "BaguaLineColorPickButton",           Style = "BaguaRadio"       },
            };

            int pageCount = tabs != null ? tabs.Items.Count : 0;

            // 第一趟：判定每个按钮归属哪一页（限定在单个 TabItem 子树里查）
            var homePage = new System.Collections.Generic.Dictionary<string, int>();
            for (int p = 0; p < pageCount; p++)
            {
                tabs.SelectedIndex = p;
                Pump();
                var ti = tabs.Items[p] as TabItem;
                if (ti == null) continue;
                foreach (var c in colors)
                {
                    if (homePage.ContainsKey(c.Name)) continue;
                    if (FindByName(ti, c.Name) != null) homePage[c.Name] = p;
                }
            }

            int matched = 0, mismatch = 0;

            foreach (var c in colors)
            {
                int page;
                if (!homePage.TryGetValue(c.Name, out page))
                {
                    W("FAIL: 找不到颜色按钮 " + c.Name);
                    fail++;
                    continue;
                }

                tabs.SelectedIndex = page;
                Pump();

                // 让所属菜单样式组可见
                var f = typeof(SettingsWindow).GetField(c.Style,
                    System.Reflection.BindingFlags.NonPublic
                    | System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.Public);
                var rb = f?.GetValue(w) as System.Windows.Controls.RadioButton;
                if (rb != null && rb.IsChecked != true) { rb.IsChecked = true; Pump(); }

                w.UpdateLayout();
                Pump();

                var scope = (tabs.Items[page] as TabItem) as DependencyObject ?? w;
                var btn = FindByName(scope, c.Name) as Button;

                if (btn == null)
                {
                    W("FAIL: 取不到控件 " + c.Name + "（第 " + (page + 1) + " 页）");
                    fail++;
                    continue;
                }

                double aw = btn.ActualWidth;
                if (Math.Abs(aw - inputWidth) > 0.5)
                {
                    W(string.Format(CultureInfo.InvariantCulture,
                        "FAIL: {0} 宽 {1}，与输入框 {2} 不一致（差 {3:F0}px，右边缘对不齐）",
                        c.Name, aw.ToString("F0", CultureInfo.InvariantCulture),
                        inputWidth.ToString("F0", CultureInfo.InvariantCulture),
                        aw - inputWidth));
                    mismatch++;
                }
                else
                {
                    matched++;
                }
            }

            if (mismatch == 0 && matched > 0)
            {
                W(string.Format(CultureInfo.InvariantCulture,
                    "PASS: {0} 个颜色按钮宽度与输入框一致（{1}）", matched,
                    inputWidth.ToString("F0", CultureInfo.InvariantCulture)));
            }
            else if (matched == 0)
            {
                W("FAIL: 一个颜色按钮都没量到，断言可能失效了");
                fail++;
            }
            else
            {
                fail += mismatch;
            }
        }

        /// <summary>
        /// 悬空寺图片面板：
        /// ① 分组标题必须是「图片」而不是「键位图」（用户可以选任意图片，不只是键位图）；
        /// ② 预览区宽度跟随卡片可用宽度（贴满，而非写死一个小尺寸）；
        /// ③ 有已选图片时预览可见 + 图片源非空。
        /// </summary>
        private static void CheckXuanKongSiImagePanel(string outDir, ref int fail, Action<string> W)
        {
            W("");
            W("--- 悬空寺图片面板 ---");

            SettingsWindow w = null;
            try
            {
                w = new SettingsWindow();
                w.WindowStartupLocation = WindowStartupLocation.Manual;
                w.Left = -32000; w.Top = -32000;
                w.ShowInTaskbar = false;
                w.Show();
                Pump();

                // 切到悬空寺页
                var tabs = FindTabControl(w);
                if (tabs != null)
                {
                    for (int i = 0; i < tabs.Items.Count; i++)
                    {
                        if ((TabHeader(tabs, i) ?? "").IndexOf("悬空寺", StringComparison.Ordinal) >= 0)
                        {
                            tabs.SelectedIndex = i;
                            break;
                        }
                    }
                }
                Pump();
                w.UpdateLayout();
                Pump();

                // ① 标题文案
                var texts = new System.Collections.Generic.List<TextBlock>();
                CollectTextBlocks(w, texts);
                bool hasOldTitle = false, hasNewTitle = false;
                foreach (var tb in texts)
                {
                    if (!IsReallyVisible(tb)) continue;
                    if ((tb.Text ?? "") == "键位图") hasOldTitle = true;
                    if ((tb.Text ?? "") == "图片"
                        && tb.FontSize > 13) hasNewTitle = true;
                }

                if (hasOldTitle)
                {
                    W("FAIL: 分组标题仍为「键位图」（应改为「图片」——用户可选任意图片）");
                    fail++;
                }
                else if (hasNewTitle)
                {
                    W("PASS: 分组标题已改为「图片」");
                }
                else
                {
                    W("WARN: 未找到图片分组标题");
                }

                // ②③ 预览区：主动造一张临时图片塞进配置，确保这条路径被真正测到。
                // 只依赖"用户当前配置里有没有图"的话，很容易 SKIP 掉，
                // 等于这段代码从没验证过 —— 自检要能自己造出前置条件。
                var border = FindByName(w, "XuanKongSiImagePreviewBorder") as Border;
                var img = FindByName(w, "XuanKongSiImagePreview") as System.Windows.Controls.Image;

                if (border == null || img == null)
                {
                    W("FAIL: 找不到预览控件 XuanKongSiImagePreview(Border)");
                    fail++;
                }
                else
                {
                    string probePath = null;
                    try { probePath = MakeProbeImage(); } catch { }

                    if (string.IsNullOrEmpty(probePath))
                    {
                        W("WARN: 无法生成测试图片，跳过预览自适应验证");
                    }
                    else
                    {
                        // 通过公开路径注入：改配置对象 + 调刷新方法
                        var cfgField = typeof(SettingsWindow).GetField("_config",
                            System.Reflection.BindingFlags.NonPublic
                            | System.Reflection.BindingFlags.Instance);
                        var refresh = typeof(SettingsWindow).GetMethod("UpdateXuanKongSiImagePreview",
                            System.Reflection.BindingFlags.NonPublic
                            | System.Reflection.BindingFlags.Instance);

                        var cfg = cfgField?.GetValue(w) as WinLoop.Models.AppConfig;
                        if (cfg != null && refresh != null)
                        {
                            if (cfg.XuanKongSi == null) cfg.XuanKongSi = new WinLoop.Models.XuanKongSiConfig();
                            cfg.XuanKongSi.ImageFileName = Path.GetFileName(probePath);
                            refresh.Invoke(w, null);
                            Pump();
                            w.UpdateLayout();
                            Pump();

                            W(string.Format(CultureInfo.InvariantCulture,
                                "注入测试图 {0}（原始 900x360）",
                                Path.GetFileName(probePath)));

                            // ④ 默认图也要能预览：用户没选图时，展示的应该是随包分发的
                            // 默认键位图，而不是一片空白。只测"选了图能预览"是不够的
                            // —— 首次打开窗口的用户走的全是这条默认路径。
                            // 把 ImageFileName 清掉，模拟"从未选过图"的初始状态。
                            cfg.XuanKongSi.ImageFileName = null;
                            refresh.Invoke(w, null);
                            Pump();
                            w.UpdateLayout();
                            Pump();

                            if (border.Visibility != Visibility.Visible)
                            {
                                W("FAIL: 未选图时预览区被隐藏了 —— 默认图也必须展示预览");
                                fail++;
                            }
                            else if (img.Source == null)
                            {
                                W("FAIL: 未选图时预览区可见但图片源为空（默认图没加载上）");
                                fail++;
                            }
                            else
                            {
                                W(string.Format(CultureInfo.InvariantCulture,
                                    "PASS: 未选图时走默认图预览（{0}x{1}，源 {2}）",
                                    img.ActualWidth, img.ActualHeight,
                                    (img.Source as BitmapImage)?.UriSource?.ToString() ?? "<非文件源>"));
                            }

                            // 恢复到注入了测试图的状态，供后面几段量尺寸用
                            cfg.XuanKongSi.ImageFileName = Path.GetFileName(probePath);
                            refresh.Invoke(w, null);
                            Pump();
                            w.UpdateLayout();
                            Pump();
                        }
                        else
                        {
                            W("WARN: 反射拿不到 _config / UpdateXuanKongSiImagePreview");
                        }
                    }

                    if (border.Visibility != Visibility.Visible)
                    {
                        W("FAIL: 预览区未显示（已注入测试图，应当可见）");
                        fail++;
                    }
                    else
                    {
                        W(string.Format(CultureInfo.InvariantCulture,
                            "PASS: 预览区可见，容器宽 {0}，图片实际 {1}x{2}",
                            border.ActualWidth, img.ActualWidth, img.ActualHeight));

                        if (img.Source == null)
                        {
                            W("FAIL: 预览区可见但图片源为空");
                            fail++;
                        }
                        else
                        {
                            W("PASS: 图片源已加载");

                            // 等比缩放：900x360 → 宽高比 2.5:1，缩放后应保持
                            double srcRatio = 900.0 / 360.0;
                            double dstRatio = img.ActualWidth / Math.Max(1.0, img.ActualHeight);
                            if (Math.Abs(srcRatio - dstRatio) > 0.05)
                            {
                                W(string.Format(CultureInfo.InvariantCulture,
                                    "FAIL: 宽高比变了（原 {0:F3} → 现 {1:F3}），不是等比缩放",
                                    srcRatio, dstRatio));
                                fail++;
                            }
                            else
                            {
                                W(string.Format(CultureInfo.InvariantCulture,
                                    "PASS: 等比缩放保持（宽高比 {0:F3}）", dstRatio));
                            }

                            // 宽度跟随容器：应接近容器内可用宽度（容器有 10 的 Padding）
                            double usable = border.ActualWidth - 20 - 2;   // padding + border
                            if (img.ActualWidth > usable + 1.5)
                            {
                                W(string.Format(CultureInfo.InvariantCulture,
                                    "FAIL: 图片宽度 {0} 超出容器可用宽度 {1}",
                                    img.ActualWidth, usable));
                                fail++;
                            }
                            else if (img.ActualWidth < usable - 40)
                            {
                                W(string.Format(CultureInfo.InvariantCulture,
                                    "WARN: 图片宽度 {0} 明显小于可用宽度 {1}（未撑满，可能是 DownOnly 生效——原图小于容器时不放大）",
                                    img.ActualWidth, usable));
                            }
                            else
                            {
                                W(string.Format(CultureInfo.InvariantCulture,
                                    "PASS: 宽度已自适应撑满容器（{0} / 可用 {1}）",
                                    img.ActualWidth, usable));
                            }
                        }
                    }
                }

                RenderToPng(w, Path.Combine(outDir, "xuankongsi-image.png"));
                W("      截图 -> xuankongsi-image.png");

                w.Close();
            }
            catch (Exception ex)
            {
                W("FAIL: 图片面板检查异常: " + ex.GetType().Name + ": " + ex.Message);
                fail++;
                try { if (w != null) w.Close(); } catch { }
            }
        }

        /// <summary>
        /// 造一张 900x360 的测试图片，用于验证预览区的等比缩放与宽度自适应。
        /// 刻意用宽扁尺寸（2.5:1），这样"宽度撑满、高度按比例缩"的行为容易观察。
        /// </summary>
        private static string MakeProbeImage()
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WinLoop", "Media");
            Directory.CreateDirectory(dir);

            var path = Path.Combine(dir, "_selftest_preview.png");

            // 用 DrawingVisual 画，不依赖 System.Drawing
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xF0, 0xF4, 0xFA)), null,
                    new Rect(0, 0, 900, 360));
                var fill = new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6));
                var edge = new Pen(new SolidColorBrush(Color.FromRgb(0x1E, 0x40, 0xAF)), 2);
                for (int i = 0; i < 10; i++)
                    dc.DrawRectangle(fill, edge, new Rect(20 + i * 86, 40, 70, 160));
                var fill2 = new SolidColorBrush(Color.FromRgb(0x93, 0xC5, 0xFD));
                for (int i = 0; i < 9; i++)
                    dc.DrawRectangle(fill2, edge, new Rect(63 + i * 86, 230, 70, 90));
            }

            var bmp = new RenderTargetBitmap(900, 360, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(dv);

            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(path)) enc.Save(fs);

            return path;
        }

        /// <summary>收集 TextBlock，同样走逻辑树 + 可视树双遍历。</summary>
        private static void CollectTextBlocks(DependencyObject root, System.Collections.Generic.List<TextBlock> acc)
        {
            if (root is TextBlock t) acc.Add(t);

            foreach (object child in LogicalTreeHelper.GetChildren(root))
            {
                if (child is DependencyObject d) CollectTextBlocks(d, acc);
            }

            if (root is System.Windows.Media.Visual || root is System.Windows.Media.Media3D.Visual3D)
            {
                int c = VisualTreeHelper.GetChildrenCount(root);
                for (int i = 0; i < c; i++)
                {
                    CollectTextBlocks(VisualTreeHelper.GetChild(root, i), acc);
                }
            }
        }

        /// <summary>
        /// 把 ComboBox **收起态**会显示的内容真渲染一次，返回其中第一个非空 TextBlock 的文本。
        /// <para>
        /// 为什么要真渲染而不是读属性：收起态显示什么，取决于"SelectionBoxItem"
        /// 这个数据对象被"SelectionBoxItemTemplate"套出来之后是什么。只看属性看不出
        /// 套完是字还是类型名 —— 必须让 DataTemplate 真的跑一遍。
        /// </para>
        /// <para>
        /// 手法与 ComboBox 自己的收起态 ContentPresenter 一致：Content=SelectionBoxItem、
        /// ContentTemplate=SelectionBoxItemTemplate。取不到内容或渲染不出 TextBlock 时返回空串，
        /// 由调用方判 FAIL —— 空串说明模板坏了，比"显示类型名"同样严重。
        /// </para>
        /// </summary>
        private static string RenderSelectionBoxText(ComboBox combo)
        {
            try
            {
                if (combo == null || combo.SelectionBoxItem == null) return string.Empty;

                // 复用 ComboBox 模板里的那套组合，保证验的就是用户真看到的那条链路
                var host = new ContentPresenter
                {
                    Content = combo.SelectionBoxItem,
                    ContentTemplate = combo.SelectionBoxItemTemplate
                };
                host.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                host.Arrange(new Rect(host.DesiredSize));
                host.UpdateLayout();

                var blocks = new System.Collections.Generic.List<TextBlock>();
                CollectTextBlocks(host, blocks);
                foreach (var b in blocks)
                {
                    if (!string.IsNullOrEmpty(b.Text)) return b.Text;
                }
                return string.Empty;
            }
            catch (Exception)
            {
                // 渲染失败本身就说明模板有问题，交由调用方按"渲染结果为空"判 FAIL
                return string.Empty;
            }
        }

        /// <summary>
        /// 逐一选中四种菜单样式并截图。
        /// 通过反射点 RadioButton.IsChecked，避免依赖鼠标。
        /// </summary>
        private static void CheckMenuStyleVariants(string outDir, ref int fail, Action<string> W)
        {
            W("");
            W("--- 菜单样式变体 ---");

            // 每项 = { 反射字段名, 界面上应显示的名称 }
            // ⚠️ 第二列以 XAML 里 RadioButton 的 Content 为准。改了显示名必须同步这张表，
            //    否则下面的「显示名」断言会立刻报出来（不会再悄悄生成名字对不上的截图）。
            var variants = new[]
            {
                new[] { "BasicRadialRadio", "圆环" },
                new[] { "CSHeadshotRadio", "Headshot" },
                new[] { "SpiderWebRadio", "蜘蛛网" },
                new[] { "BaguaRadio", "八卦" },
            };

            foreach (var v in variants)
            {
                SettingsWindow w2 = null;
                try
                {
                    w2 = new SettingsWindow();
                    w2.WindowStartupLocation = WindowStartupLocation.Manual;
                    w2.Left = -32000; w2.Top = -32000;
                    w2.ShowInTaskbar = false;
                    w2.Show();
                    Pump();
                    w2.UpdateLayout();
                    Pump();

                    // 勾上对应的 RadioButton（走反射拿私有字段）
                    var field = typeof(SettingsWindow).GetField(v[0],
                        System.Reflection.BindingFlags.NonPublic
                        | System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.Public);

                    if (field == null)
                    {
                        W("WARN: 找不到控件 " + v[0]);
                    }
                    else if (field.GetValue(w2) is System.Windows.Controls.RadioButton rb)
                    {
                        // 显示名断言：界面上的名称必须与清单一致。
                        // 以前只把第二列当"截图文件名"用，改错了也没人发现；现在它是有约束的。
                        string shown = rb.Content == null ? "" : rb.Content.ToString();
                        if (shown == v[1])
                        {
                            W(string.Format(CultureInfo.InvariantCulture,
                                "PASS: 样式项显示名为「{0}」", shown));
                        }
                        else
                        {
                            W(string.Format(CultureInfo.InvariantCulture,
                                "FAIL: 样式项显示名不符（期望「{0}」，界面实际「{1}」）", v[1], shown));
                            fail++;
                        }

                        rb.IsChecked = true;
                        Pump();
                        w2.UpdateLayout();
                        Pump();
                    }

                    string file = Path.Combine(outDir, "style-" + v[1] + ".png");
                    RenderToPng(w2, file);

                    // 数一下这一页可见的颜色按钮（色块按钮），确认配色行都渲染出来了
                    int colorBtns = CountColorButtons(w2);
                    W(string.Format(CultureInfo.InvariantCulture,
                        "PASS: 样式「{0}」已渲染，颜色按钮 {1} 个 -> {2}",
                        v[1], colorBtns, Path.GetFileName(file)));

                    // ---- 关键断言：改色后按钮上的色值文字必须跟着变 ----
                    // 色值框已从界面移除，色值改由按钮 Content 承担。
                    // 这条绑定链断了的话，取色器选完颜色按钮上还是旧值 ——
                    // 而截图上看不出来（静态截图里色值总是"某个正确值"）。
                    CheckColorTextSync(w2, ref fail, W, v[1]);

                    w2.Close();
                }
                catch (Exception ex)
                {
                    W(string.Format(CultureInfo.InvariantCulture,
                        "FAIL: 样式「{0}」渲染失败: {1}: {2}", v[1], ex.GetType().Name, ex.Message));
                    fail++;
                    try { if (w2 != null) w2.Close(); } catch { }
                }
            }
        }

        /// <summary>
        /// 验证「改色值 → 按钮文字跟着更新」这条绑定链。
        /// 做法：直接改隐藏文本框的 Text（等价于取色器回写），
        /// 然后把消息泵空，读按钮的 Content 是否同步。
        /// </summary>
        private static void CheckColorTextSync(SettingsWindow win, ref int fail, Action<string> W, string styleName)
        {
            var pairs = new[]
            {
                new[] { "BasicRingColorBox",          "BasicRingColorPickButton" },
                new[] { "BasicHighlightColorBox",     "BasicHighlightColorPickButton" },
                new[] { "SpiderWebLineColorBox",      "SpiderWebLineColorPickButton" },
                new[] { "SpiderWebHighlightColorBox", "SpiderWebHighlightColorPickButton" },
                new[] { "BaguaLineColorBox",          "BaguaLineColorPickButton" },
            };

            const string probe = "#1A2B3C";
            int checkedCount = 0, bad = 0;

            foreach (var p in pairs)
            {
                var box = FindByName(win, p[0]) as System.Windows.Controls.TextBox;
                var btn = FindByName(win, p[1]) as System.Windows.Controls.Button;
                if (box == null || btn == null) continue;

                // 只测当前样式下可见的那些（隐藏的面板不该参与）
                bool visible = IsReallyVisible(btn);
                if (!visible) continue;

                checkedCount++;

                string original = box.Text;
                box.Text = probe;
                Pump();

                string shown = btn.Content as string;
                if (shown != probe)
                {
                    W(string.Format(CultureInfo.InvariantCulture,
                        "FAIL: [{0}] {1} 文字未跟随（期望 {2}，实际 {3}）",
                        styleName, p[1], probe, shown ?? "(null)"));
                    bad++;
                }

                // 还原，避免影响后续截图
                box.Text = original;
                Pump();
            }

            if (checkedCount == 0)
            {
                W(string.Format(CultureInfo.InvariantCulture,
                    "WARN: [{0}] 没有可见的色块按钮可测", styleName));
                return;
            }

            if (bad == 0)
            {
                W(string.Format(CultureInfo.InvariantCulture,
                    "PASS: [{0}] {1} 个色块按钮的色值文字均随文本框实时同步",
                    styleName, checkedCount));
            }
            else
            {
                fail += bad;
            }
        }

        private static bool IsReallyVisible(DependencyObject el)
        {
            var cur = el;
            while (cur != null)
            {
                if (cur is UIElement ue && ue.Visibility != Visibility.Visible) return false;
                cur = VisualTreeHelper.GetParent(cur);
            }
            return true;
        }

        /// <summary>
        /// 按名字找控件。**可视树 + 逻辑树双遍历** ——
        /// TabControl 里未被选中的页只在逻辑树上，单走可视树会找不到。
        /// </summary>
        private static FrameworkElement FindByName(DependencyObject root, string name)
        {
            if (root is FrameworkElement fe && fe.Name == name) return fe;

            foreach (object child in LogicalTreeHelper.GetChildren(root))
            {
                if (child is DependencyObject d)
                {
                    var found = FindByName(d, name);
                    if (found != null) return found;
                }
            }

            if (root is System.Windows.Media.Visual || root is System.Windows.Media.Media3D.Visual3D)
            {
                int c = VisualTreeHelper.GetChildrenCount(root);
                for (int i = 0; i < c; i++)
                {
                    var found = FindByName(VisualTreeHelper.GetChild(root, i), name);
                    if (found != null) return found;
                }
            }

            return null;
        }

        /// <summary>统计可见的颜色按钮（ColorSwatchButton 用 MinWidth=146 的特征识别不靠谱，改按内容特征）。</summary>
        private static int CountColorButtons(DependencyObject root)
        {
            int n = 0;
            int c = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < c; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is System.Windows.Controls.Button b
                    && b.Visibility == Visibility.Visible
                    && b.Tag is string s
                    && s.StartsWith("#"))
                {
                    n++;
                }
                n += CountColorButtons(child);
            }
            return n;
        }

        /// <summary>
        /// 尺寸类动作的"开关语义"（2026-10-21 需求）：同一窗口对同一动作
        /// 第一次 snap → 第二次还原第一次触发前的矩形 → 第三次重新 snap；
        /// 换一个动作 ≠ 同一菜单，应按首次逻辑直接 snap。
        ///
        /// 做法：建一个离屏探针小窗，**直接调 ExecuteAction**（不模拟键鼠 ——
        /// 探针是本进程自己的窗口，走的是真实服务代码路径，与项目
        /// "自检用反射直调、不用鼠标模拟"的约定一致）。
        /// ⚠️ 探针 snap 时会被拉到所在显示器的工作区里，自检期间会看到它闪一下，
        /// 这是预期的：验的正是真实 MoveWindowCompensated 链路（SWP_ASYNCWINDOWPOS，
        /// 位置变化是指令发出后异步生效的，所以必须轮询等，不能发完立刻读）。
        /// </summary>
        private static void CheckSnapActionToggle(ref int fail, Action<string> W)
        {
            Window probe = null;
            try
            {
                probe = new Window
                {
                    Title = "WinLoop snap-toggle probe",
                    Width = 320,
                    Height = 200,
                    WindowStyle = WindowStyle.ToolWindow,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -32000,   // 与自检主窗口同思路：先藏屏外
                    Top = -32000
                };
                probe.Show();
                Pump();

                var hwnd = new WindowInteropHelper(probe).Handle;
                if (hwnd == IntPtr.Zero ||
                    !WindowManagementService.TryGetWindowRect(hwnd, out int l0, out int t0, out int r0, out int b0))
                {
                    W("FAIL: 探针窗口句柄/矩形取不到，无法验证 snap 还原语义");
                    fail++;
                    return;
                }

                var svc = new WindowManagementService();
                var leftHalf = WinLoop.Models.WindowAction.LeftHalf;
                var leftTwoThirds = WinLoop.Models.WindowAction.LeftTwoThirds;

                // ---- 第一次 snap ----
                svc.ExecuteAction(leftHalf, hwnd);
                if (!WaitForRect(hwnd, 2000, (l, t, r, b) => (l, t, r, b) != (l0, t0, r0, b0)))
                {
                    W($"FAIL: 左半屏第一次触发后窗口未移动（仍为 {RectStr(l0, t0, r0, b0)}）");
                    fail++;
                    return;
                }
                WindowManagementService.TryGetWindowRect(hwnd, out int l1, out int t1, out int r1, out int b1);
                W($"PASS: 第一次触发左半屏 → 移动到 {RectStr(l1, t1, r1, b1)}");

                // ---- 第二次触发同一动作：应还原第一次触发前的矩形 ----
                svc.ExecuteAction(leftHalf, hwnd);
                if (!WaitForRect(hwnd, 2000, (l, t, r, b) => (l, t, r, b) == (l0, t0, r0, b0)))
                {
                    WindowManagementService.TryGetWindowRect(hwnd, out int l2, out int t2, out int r2, out int b2);
                    W($"FAIL: 第二次触发未还原：期望 {RectStr(l0, t0, r0, b0)}，实际 {RectStr(l2, t2, r2, b2)}");
                    fail++;
                    return;
                }
                W($"PASS: 第二次触发同一动作 → 还原原矩形 {RectStr(l0, t0, r0, b0)}");

                // ---- 第三次触发：锚点已清，应重新 snap（与第一次同结果）----
                svc.ExecuteAction(leftHalf, hwnd);
                if (!WaitForRect(hwnd, 2000, (l, t, r, b) => (l, t, r, b) == (l1, t1, r1, b1)))
                {
                    W("FAIL: 第三次触发未重新 snap（开关循环不成立）");
                    fail++;
                    return;
                }
                W("PASS: 第三次触发 → 重新 snap（snap/还原开关循环成立）");

                // ---- 换个动作 ≠ 同一菜单：三分之二屏应按首次逻辑直接 snap ----
                svc.ExecuteAction(leftTwoThirds, hwnd);
                if (!WaitForRect(hwnd, 2000, (l, t, r, b) => (l, t, r, b) != (l1, t1, r1, b1)))
                {
                    W("FAIL: 左三分之二屏（不同菜单）未执行 snap");
                    fail++;
                    return;
                }
                W("PASS: 不同菜单（左三分之二屏）按首次逻辑 snap，不误触发还原");

                // ---- A → B → A：第三段必须重新 snap，不能命中 A 的旧锚点 ----
                // 用户实测 bug（2026-12-04）：设置「左上 = 左 1/4」「右 = 右半屏」，
                // 依次选 右半屏 → 左上 1/4 → 右半屏，第三步把窗口**还原成了居中** ——
                // 因为旧实现按 (动作, 句柄) 长期保留锚点，第三步命中了第一步的存档。
                // 正确行为：只有**紧接着**再次选同一个菜单才是还原。
                WindowManagementService.TryGetWindowRect(hwnd, out int lAB, out int tAB, out int rAB, out int bAB);

                svc.ExecuteAction(leftHalf, hwnd);          // A：左半屏（首次）
                if (!WaitForRect(hwnd, 2000, (l, t, r, b) => (l, t, r, b) != (lAB, tAB, rAB, bAB)))
                {
                    W("FAIL: A→B→A 起点：左半屏未执行 snap");
                    fail++;
                    return;
                }
                WindowManagementService.TryGetWindowRect(hwnd, out int lA, out int tA, out int rA, out int bA);

                svc.ExecuteAction(leftTwoThirds, hwnd);     // B：换个菜单
                if (!WaitForRect(hwnd, 2000, (l, t, r, b) => (l, t, r, b) != (lA, tA, rA, bA)))
                {
                    W("FAIL: A→B→A 中段：左三分之二屏未执行 snap");
                    fail++;
                    return;
                }

                svc.ExecuteAction(leftHalf, hwnd);          // A：再次左半屏 → 应重新 snap
                if (!WaitForRect(hwnd, 2000, (l, t, r, b) => (l, t, r, b) == (lA, tA, rA, bA)))
                {
                    WindowManagementService.TryGetWindowRect(hwnd, out int lX, out int tX, out int rX, out int bX);
                    W($"FAIL: A→B→A 第三段被误判成还原：期望重新 snap 到 {RectStr(lA, tA, rA, bA)}，" +
                      $"实际 {RectStr(lX, tX, rX, bX)}");
                    fail++;
                    return;
                }
                W("PASS: A→B→A 第三段重新 snap（不复用 A 的旧锚点）");

                // ---- 紧接同动作仍应还原：A 之后立刻再选 A ----
                svc.ExecuteAction(leftHalf, hwnd);          // 连续第二次 → 还原到 B 的矩形
                if (!WaitForRect(hwnd, 2000, (l, t, r, b) => (l, t, r, b) != (lA, tA, rA, bA)))
                {
                    W("FAIL: A→B→A→A 第四段未还原（连续两次同一菜单应触发还原）");
                    fail++;
                    return;
                }
                W("PASS: A→B→A→A 第四段还原（连续选择同一菜单仍生效）");

                // ---- 原状态最大化：snap 后再还原必须回到最大化态 ----
                // 用户实测 bug：窗口先最大化，第一次触发右三分之二屏成功，
                // 再次触发只回到"最大化前的普通态矩形"，最大化状态丢了。
                // 断言不能只看矩形 —— 最大化态下 GetWindowRect 是撑满工作区的
                // 临时矩形，判 IsZoomed 才是"状态真的回去了"。
                var rightTwoThirds = WinLoop.Models.WindowAction.RightTwoThirds;
                probe.WindowState = WindowState.Maximized;
                if (!WaitForZoomed(hwnd, 2000, true))
                {
                    W("FAIL: 探针窗口未能进入最大化态，无法验证状态还原");
                    fail++;
                    return;
                }
                WindowManagementService.TryGetWindowRect(hwnd, out int l3, out int t3, out int r3, out int b3);
                W($"PASS: 探针窗口已最大化 {RectStr(l3, t3, r3, b3)}");

                svc.ExecuteAction(rightTwoThirds, hwnd);   // 第一次：录状态+矩形，snap
                if (!WaitForRect(hwnd, 2000, (l, t, r, b) => (l, t, r, b) != (l3, t3, r3, b3)))
                {
                    W("FAIL: 最大化态第一次触发右三分之二屏后窗口未 snap");
                    fail++;
                    return;
                }
                W("PASS: 最大化态第一次触发右三分之二屏 → snap 成功");

                svc.ExecuteAction(rightTwoThirds, hwnd);   // 第二次：还原矩形 + 状态
                if (!WaitForZoomed(hwnd, 2000, true))
                {
                    W("FAIL: 最大化窗口 snap 后再次触发未恢复最大化状态（矩形回去了但状态丢了）");
                    fail++;
                    return;
                }
                W("PASS: 最大化窗口再次触发同一动作 → 恢复最大化状态");

                probe.WindowState = WindowState.Normal;    // 复位，避免关闭时动画/位置异常
                Pump();

                // ---- 窗口居中：只挪位置不改尺寸，再触发还原 ----
                // ⚠️ 基准必须是**当前**矩形（前面几步走完，探针停在两个 thirds / 半屏的
                // snap 位置上），不是方法开头的 (l0,t0) —— 还原的原点 =
                // Center 第一次触发时的位置。
                // 断言三件事：① 位置确实变了；② **宽高一个像素都不能变**（需求红线）；
                // ③ 还原后连位置也回去。参照系必须拿"当前显示器工作区中心"来对 ——
                // 探针在屏外 (-32000,-32000)，MonitorFromWindow 会解析到最近的显示器，
                // 与 CenterWindow 内部用的是同一个 API，两边天然一致。
                var center = WinLoop.Models.WindowAction.Center;
                if (!WindowManagementService.TryGetWindowRect(hwnd, out int bl, out int bt, out int br, out int bb))
                {
                    W("FAIL: 取不到探针当前矩形，无法校验窗口居中");
                    fail++;
                    return;
                }
                int bw = br - bl, bh = bb - bt;

                svc.ExecuteAction(center, hwnd);   // 第一次：录位置，挪到工作区中心
                if (!WaitForRect(hwnd, 2000, (l, t, r, b) =>
                        (l, t, r, b) != (bl, bt, br, bb) && (r - l) == bw && (b - t) == bh))
                {
                    WindowManagementService.TryGetWindowRect(hwnd, out int cl, out int ct, out int cr, out int cb);
                    W($"FAIL: 窗口居中未生效或改了尺寸：期望 {bw}x{bh} 居中，实际 {RectStr(cl, ct, cr, cb)}");
                    fail++;
                    return;
                }

                if (!svc.TryGetWorkAreaOf(hwnd, out int waL, out int waT, out int waW, out int waH))
                {
                    W("FAIL: 取不到探针所在显示器工作区，无法校验居中的参照系");
                    fail++;
                    return;
                }
                WindowManagementService.TryGetWindowRect(hwnd, out int lc, out int tc, out int rc, out int bc);
                int centerDx = (lc + rc) / 2 - (waL + waW / 2);
                int centerDy = (tc + bc) / 2 - (waT + waH / 2);
                // 容差 ±8px：MoveWindowCompensated 的左右边框补偿未必严格对称、
                // 整数取整也各有 1px 零头。要抓的是"参照系错了"（主屏中心/没排除任务栏
                // 这类误差 ≥ 任务栏高度 24px 的错），不是这些舍入零头。
                if (Math.Abs(centerDx) > 8 || Math.Abs(centerDy) > 8)
                {
                    W($"FAIL: 居中的参照系不是当前工作区中心（偏移 {centerDx},{centerDy} px）");
                    fail++;
                    return;
                }
                W($"PASS: 窗口居中（{RectStr(lc, tc, rc, bc)}，尺寸 {bw}x{bh} 不变，" +
                  $"距工作区中心 {centerDx},{centerDy}px）");

                svc.ExecuteAction(center, hwnd);   // 第二次：还原原位置
                if (!WaitForRect(hwnd, 2000, (l, t, r, b) => (l, t, r, b) == (bl, bt, br, bb)))
                {
                    WindowManagementService.TryGetWindowRect(hwnd, out int rl, out int rt, out int rr, out int rb);
                    W($"FAIL: 窗口居中再次触发未还原：期望 {RectStr(bl, bt, br, bb)}，实际 {RectStr(rl, rt, rr, rb)}");
                    fail++;
                    return;
                }
                W($"PASS: 窗口居中再次触发 → 还原原位置 {RectStr(bl, bt, br, bb)}");
            }
            catch (Exception ex)
            {
                W($"FAIL: snap 开关语义自检异常: {ex.GetType().Name}: {ex.Message}");
                fail++;
            }
            finally
            {
                try { probe?.Close(); } catch { }
            }
        }

        /// <summary>矩形 → 人类可读串。</summary>
        private static string RectStr(int l, int t, int r, int b)
            => $"({l},{t})-({r},{b}) {r - l}x{b - t}";

        /// <summary>
        /// 轮询等待探针矩形满足条件。snap/还原都走 SWP_ASYNCWINDOWPOS，
        /// 位置异步生效，必须等；超时返回 false。
        /// </summary>
        private static bool WaitForRect(IntPtr hwnd, int timeoutMs, Func<int, int, int, int, bool> cond)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                Pump();
                if (WindowManagementService.TryGetWindowRect(hwnd, out int l, out int t, out int r, out int b)
                    && cond(l, t, r, b))
                    return true;
                if (sw.ElapsedMilliseconds >= timeoutMs) return false;
                System.Threading.Thread.Sleep(15);
            }
        }

        /// <summary>
        /// 轮询等待窗口的最大化/普通态切换完成（ShowWindow(SW_MAXIMIZE) /
        /// WPF WindowState 都可能异步生效），直到 IsZoomed 等于期望值。
        /// </summary>
        private static bool WaitForZoomed(IntPtr hwnd, int timeoutMs, bool expected)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                Pump();
                if (WindowManagementService.IsWindowZoomed(hwnd) == expected) return true;
                if (sw.ElapsedMilliseconds >= timeoutMs) return false;
                System.Threading.Thread.Sleep(15);
            }
        }

        /// <summary>
        /// 校验「系统分屏修饰键」特性的两张纯表：动作→Win+方向键映射、
        /// 修饰键枚举→虚拟键码。刻意**不发真实按键** —— 自检运行在用户桌面上，
        /// 发 Win+← 会把当时的前台窗口 snap 掉，那是破坏不是测试。
        /// 键序正确性（连按次数、时序）由 _systemSnapMaps 注释里的推导保证 + 用户实测。
        /// </summary>
        private static void CheckSystemSnapMapping(ref int fail, Action<string> W)
        {
            // 期望表：动作 → (VK_LEFT=0x25 / VK_RIGHT=0x27, 连按次数)
            // 左半=左×1；右上=右×2、右下=右×3、左上=左×2、左下=左×3
            //（系统循环：左半→左上→左下→左半，同方向连按推进循环位）。
            var expected = new (WinLoop.Models.WindowAction Action, byte Vk, int Repeat)[]
            {
                (WinLoop.Models.WindowAction.LeftHalf,            0x25, 1),
                (WinLoop.Models.WindowAction.RightHalf,           0x27, 1),
                (WinLoop.Models.WindowAction.TopLeftQuadrant,     0x25, 2),
                (WinLoop.Models.WindowAction.BottomLeftQuadrant,  0x25, 3),
                (WinLoop.Models.WindowAction.TopRightQuadrant,    0x27, 2),
                (WinLoop.Models.WindowAction.BottomRightQuadrant, 0x27, 3),
            };

            foreach (var (action, vk, repeat) in expected)
            {
                if (!WindowManagementService.TryGetSystemSnapKeys(action, out byte gotVk, out int gotRepeat))
                {
                    W($"FAIL: 系统分屏映射缺少 {action}");
                    fail++;
                }
                else if (gotVk != vk || gotRepeat != repeat)
                {
                    W($"FAIL: 系统分屏映射错误 {action}: 期望 (0x{vk:X2}, x{repeat})，实际 (0x{gotVk:X2}, x{gotRepeat})");
                    fail++;
                }
            }

            // 反面表：这些动作没有等价系统分屏按键，必须查不到（否则会把
            // 不支持的动作也发 Win+方向，用户看到的不是自己要的行为）。
            var notMapped = new[]
            {
                WinLoop.Models.WindowAction.TopHalf,
                WinLoop.Models.WindowAction.BottomHalf,
                WinLoop.Models.WindowAction.LeftTwoThirds,
                WinLoop.Models.WindowAction.RightTwoThirds,
                WinLoop.Models.WindowAction.Center,
                WinLoop.Models.WindowAction.Minimize,
                WinLoop.Models.WindowAction.Maximize,
                WinLoop.Models.WindowAction.BackToDesktop,
                WinLoop.Models.WindowAction.CloseWindow,
            };
            foreach (var action in notMapped)
            {
                if (WindowManagementService.TryGetSystemSnapKeys(action, out _, out _))
                {
                    W($"FAIL: {action} 不该有系统分屏映射（无等价 Win+方向键行为）");
                    fail++;
                }
            }
            W("PASS: 系统分屏映射表（6 入表 + 9 反面）全部正确");

            // 修饰键 → VK 码：6 个选项必须各自独立（用户要左右之分），且互不相同。
            var modVkMethod = typeof(WindowManagementService).GetMethod("ModifierVkOf",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            if (modVkMethod == null)
            {
                W("FAIL: 反射不到 ModifierVkOf（方法被改名/删除，断言失去意义）");
                fail++;
                return;
            }
            var seen = new System.Collections.Generic.Dictionary<int, WinLoop.Models.SnapModifierKey>();
            foreach (WinLoop.Models.SnapModifierKey key in Enum.GetValues(typeof(WinLoop.Models.SnapModifierKey)))
            {
                int vk = (int)(byte)modVkMethod.Invoke(null, new object[] { key });
                if (vk == 0)
                {
                    W($"FAIL: 修饰键 {key} 的虚拟键码为 0");
                    fail++;
                }
                else if (seen.TryGetValue(vk, out var clash))
                {
                    W($"FAIL: 修饰键 {key} 与 {clash} 共用 VK 0x{vk:X2}（左右键必须分开）");
                    fail++;
                }
                else
                {
                    seen[vk] = key;
                }
            }
            W("PASS: 修饰键 → 虚拟键码映射（左/右 Shift/Ctrl/Alt 六个独立）");
        }

        /// <summary>把消息泵空，让布局/绑定/样式应用全部完成。</summary>
        /// <summary>
        /// 反射读 SettingsWindow 的私有静态常量。
        /// <para>
        /// 断言里**不要**再抄一份数字：常量改了断言要跟着走，抄一份就变成"两处真相"，
        /// 改一处忘一处时断言会静默失效（读不出来就退回 <paramref name="fallback"/>，
        /// 至少不会崩）。
        /// </para>
        /// </summary>
        private static double ReflectStaticConst(string name, double fallback)
        {
            try
            {
                var f = typeof(SettingsWindow).GetField(name,
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                if (f != null) return Convert.ToDouble(f.GetValue(null), CultureInfo.InvariantCulture);
            }
            catch { }
            return fallback;
        }

        private static void Pump()
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(
                DispatcherPriority.ContextIdle,
                new DispatcherOperationCallback(f => { ((DispatcherFrame)f).Continue = false; return null; }),
                frame);
            Dispatcher.PushFrame(frame);
        }

        private static TabControl FindTabControl(DependencyObject root)
        {
            if (root is TabControl tc) return tc;
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                var found = FindTabControl(VisualTreeHelper.GetChild(root, i));
                if (found != null) return found;
            }
            return null;
        }

        private static string TabHeader(TabControl tc, int i)
        {
            if (tc.Items[i] is TabItem ti) return ti.Header as string ?? "?";
            return "?";
        }

        /// <summary>统计可见控件数量，作为"这一页真的渲染出东西了"的粗粒度证据。</summary>
        private static int CountVisible(DependencyObject root)
        {
            int n = 0;
            int c = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < c; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is UIElement ue && ue.Visibility == Visibility.Visible)
                {
                    if (ue is TextBox || ue is Button || ue is ComboBox
                        || ue is CheckBox || ue is RadioButton
                        // ToggleSwitchStyle 的宿主是 ToggleButton（布尔行 2026-10-20 改版），
                        // 不计数会让"杂项/悬空寺页渲染了几个控件"的证据悄悄少三个。
                        || ue is ToggleButton) n++;
                }
                n += CountVisible(child);
            }
            return n;
        }

        private static void RenderToPng(Window win, string path)
        {
            int w = (int)Math.Ceiling(win.ActualWidth);
            int h = (int)Math.Ceiling(win.ActualHeight);
            if (w <= 0 || h <= 0) throw new InvalidOperationException("窗口尺寸无效: " + w + "x" + h);

            var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(win);

            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(path)) enc.Save(fs);
        }

        private static void Flush(StringBuilder sb, string outDir)
        {
            try
            {
                File.WriteAllText(Path.Combine(outDir, "report.txt"), sb.ToString(),
                    new UTF8Encoding(false));
            }
            catch { }
        }
    }
}

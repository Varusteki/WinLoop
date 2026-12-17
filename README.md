<div align="center">
  <img src="docs/logo.png" width="120" alt="WinLoop">
</div>

# WinLoop

Windows 上的鼠标手势窗口管理工具。**按住鼠标中键 → 选方向 → 松手**，一步完成分屏、最大化、居中。

[![Release](https://img.shields.io/github/v/release/Varusteki/WinLoop)](https://github.com/Varusteki/WinLoop/releases)
[![.NET](https://img.shields.io/badge/.NET%20Core-3.1-purple.svg)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-brightgreen.svg)](#)

## 特点

- **4 种菜单样式** —— 圆环 / Headshot（八角星，默认）/ 蜘蛛网 / 八卦
- **15 种窗口动作** —— 二分屏、四分屏、三分之二屏、居中、最小化、最大化、关闭、回到桌面
- **开关语义** —— 尺寸类动作**紧接着**再选一次，即还原原来的尺寸、位置和窗口状态（中间换过菜单或做过别的操作则重新开始）
- **系统分屏改道** —— 按住修饰键（默认左 Alt）触发时，改走 Windows 原生的 `Win+方向键` 分屏
- **悬空寺覆盖层** —— 双击触发键显示双拼键位图 / Markdown / 网页，ESC 收起
- **多屏与高 DPI** —— Per-Monitor V2，混合缩放不错位

## 安装

从 [Releases](https://github.com/Varusteki/WinLoop/releases/latest) 下载 `WinLoop_*.exe` 安装并运行，程序常驻系统托盘。

**系统要求**：Windows 10 / 11（64 位）· [.NET Core 3.1 Runtime](https://dotnet.microsoft.com/download/dotnet/3.1) · 带中键的鼠标

> 本项目代码完全由 AI 编写。

## 使用

1. **按住中键**约 0.2 秒，菜单在指针处弹出
2. **移动指针**选择方向，对应扇区高亮
3. **松开中键**执行

高亮只取决于方向、不取决于距离 —— 指针甩到屏幕另一角也照样保持选中；只有正落在圆心（方向无定义）时不高亮，此时松手不执行任何动作。

**打开设置**：双击托盘图标，或右键托盘图标 →「设置」。

### 默认操作布局

8 个扇区从 12 点钟方向起顺时针编号为 `Position1` ~ `Position8`，对应关系如下（可在设置页逐项修改）：

| 方向 | 扇区 | 默认动作 |
|---|---|---|
| ↑ | Position1 | 最大化 |
| ↗ | Position2 | 右上 1/4 |
| → | Position3 | 右 2/3 |
| ↘ | Position4 | 回到桌面 |
| ↓ | Position5 | 最小化 |
| ↙ | Position6 | 左下 1/4 |
| ← | Position7 | 左 2/3 |
| ↖ | Position8 | 左上 1/4 |

### 自定义

每个扇区的动作、菜单样式与大小、配色、触发延时（默认 200ms）、开机自启、托盘行为都可在设置页调整。菜单配色内置 RGB / HSV / HSL / HEX 四格式互转的取色器。

## 开发

需要 .NET Core 3.1 SDK 与 PowerShell。

```powershell
# 调试编译
dotnet build WinLoop\WinLoop.csproj -c Debug

# 构建（清 bin/obj → publish → 打开产物目录）
.\job-build.ps1

# 打包安装程序（需 Inno Setup，缺失时降级为免安装 zip）
.\job-pack.ps1
```

版本号有两处：脚本参数 `-Version V1.3.0`（产物命名）与 `WinLoop.csproj` 的 `<Version>`（文件属性）。

**运行时自检**（编译期查不出、只有运行时才暴露的问题）：

```powershell
.\build\latest\WinLoop.exe --fontcheck     .\fontcheck.txt    # 内嵌字体解析与字重
.\build\latest\WinLoop.exe --settingscheck .\probe-out\sc     # 构造设置窗口并逐页截图断言
```

**目录结构**

```
WinLoop/
├── WinLoop/                主程序
│   ├── Menus/              4 种菜单样式的绘制与命中判定
│   ├── UI/                 菜单覆盖层、设置窗口、悬空寺覆盖层、取色器
│   ├── SystemIntegration/  全局鼠标/键盘钩子、窗口操作、开机自启
│   ├── Config/ Models/     配置读写与数据结构
│   └── Resources/          内嵌字体、图标、键位图
├── Tools/                  开发期验证工具（不随包分发）
└── *.ps1                   构建 / 打包 / 打开产物目录
```

## 文档

| 文档 | 内容 |
|---|---|
| [产品需求文档](PRD.md) | 功能定位、设置项与默认值、版本改动记录 |
| [技术设计文档](WinLoop_Technical_Design.md) | 架构、核心模块、关键问题的根因与解法 |
| [docs/archive](docs/archive/) | 开发过程归档（旧文件备份、方案对比稿） |

## 版本

当前 **v1.3.0-202612171645**（2026-12-17）：设置界面视觉刷新（冷调浅灰蓝令牌、导航品牌区
与版本号、可选卡片式单选、带进度条的滑块、细轨滚动条、预览窗分段控件、取色器同源配色）；
「操作配置」页改为**八向环形布局** —— 8 个紧凑动作下拉框按扇区方位环绕菜单，8 条放射短线
从锚点直达选项框，无折线无走廊；同时修复取消回退修饰键运行态、数字输入框失焦回写、
配置原子写入、悬空寺触发键语义、开机自启动关闭残留等 5 项问题。

**v1.3.0**（2026-12-12）：换新图标 —— 完整圆环 + 右上方 45° 一格高亮，环色与
高亮色直接取软件的默认值（`#C0C0C0` / `#007AFF`），内外比 0.56，与菜单的实际渲染
逐项对齐；取代此前 16px 下糊成一团噪点的旧标。
**v1.2.1** 修正了尺寸类动作「开关语义」的判定（只有**紧接着**再选同一菜单才还原），
**v1.2** 为健壮性与安全收尾，**v1.1** 为中键手势卡顿专项修复。详见
[Releases](https://github.com/Varusteki/WinLoop/releases)。

后续计划：手势识别 · 自定义快捷键 · 主题系统 · 插件系统。

## 致谢

灵感与交互设计参考 [Loop](https://github.com/MrKai77/Loop)，
Windows 鼠标钩子实现参考 [WGestures](https://github.com/yingDev/WGestures)。

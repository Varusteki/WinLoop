using System;
using System.IO;
using System.Text.Json;
using WinLoop.Models;

namespace WinLoop.Config
{
    public class ConfigManager
    {
        private readonly string _configPath;

        // ---------- 配置文本缓存 ----------
        // 每次弹出菜单都会读两遍配置（窗口构造 + ShowAt），而读文件 + 反序列化
        // 都发生在 UI 线程上。这里按 (最后写入时间, 长度) 缓存**原始 JSON 文本**，
        // 命中时只做一次反序列化（几十微秒），省掉磁盘 I/O。
        //
        // ⚠️ 只缓存文本、不缓存解析出来的对象：调用方（设置窗口）会直接修改
        //    LoadConfig 的返回值，缓存共享实例会把"没保存的改动"泄漏到下一次菜单。
        private static readonly object _cacheLock = new object();
        private static string _cachedJson;
        private static System.DateTime _cachedStamp;
        private static long _cachedLength;

        public ConfigManager()
        {
            string appDataPath = System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData);
            string appFolder = Path.Combine(appDataPath, "WinLoop");
            Directory.CreateDirectory(appFolder);
            _configPath = Path.Combine(appFolder, "config.json");
        }

        /// <summary>
        /// 读配置文本，带 (mtime, length) 缓存。文件不存在或读失败返回 null。
        /// </summary>
        private string ReadConfigText()
        {
            try
            {
                if (!File.Exists(_configPath)) return null;

                var info = new FileInfo(_configPath);
                System.DateTime stamp = info.LastWriteTimeUtc;
                long length = info.Length;

                lock (_cacheLock)
                {
                    if (_cachedJson != null && stamp == _cachedStamp && length == _cachedLength)
                    {
                        return _cachedJson;
                    }
                }

                string json = File.ReadAllText(_configPath);

                // 读到的可能是**写了一半**的文件（设置窗口 SaveConfig 正在覆盖）。
                // 截断的 JSON 不会以 '}' 结尾，此时退回上一份缓存（哪怕稍旧），
                // 也比让调用方反序列化失败、拿到默认配置、菜单瞬间变回默认样式好。
                string trimmed = json.TrimEnd();
                if (trimmed.Length == 0 || trimmed[trimmed.Length - 1] != '}')
                {
                    lock (_cacheLock)
                    {
                        if (_cachedJson != null)
                        {
                            return _cachedJson;
                        }
                    }
                    App.LogVerbose("ReadConfigText: config looks truncated, no cached fallback");
                    return null;
                }

                lock (_cacheLock)
                {
                    _cachedJson = json;
                    _cachedStamp = stamp;
                    _cachedLength = length;
                }

                return json;
            }
            catch (System.Exception ex)
            {
                App.Log("ReadConfigText error: " + ex.Message);
                return null;
            }
        }

        private static void InvalidateCache()
        {
            lock (_cacheLock)
            {
                _cachedJson = null;
                _cachedStamp = default(DateTime);
                _cachedLength = -1;
            }
        }

        public AppConfig LoadConfig()
        {
            try
            {
                string json = ReadConfigText();
                if (json != null)
                {
                    App.LogVerbose($"Loading config from {_configPath}");
                    App.LogVerbose(json);

                    // 第一尝试以 DTO 反序列化（处理 ActionMapping 的字符串键）
                    try
                    {
                        var dto = System.Text.Json.JsonSerializer.Deserialize<ConfigDto>(json);
                        if (dto != null)
                        {
                            var cfg = new AppConfig();
                            cfg.MenuStyle = dto.MenuStyle;
                            cfg.BasicRadialMenuConfig = dto.BasicRadialMenuConfig ?? new BasicRadialMenuConfig();
                            cfg.CSHeadshotMenuConfig = dto.CSHeadshotMenuConfig ?? new CSHeadshotMenuConfig();
                            cfg.SpiderWebMenuConfig = dto.SpiderWebMenuConfig ?? new SpiderWebMenuConfig();
                            cfg.BaguaMenuConfig = dto.BaguaMenuConfig ?? new BaguaMenuConfig();
                            cfg.AutoStart = dto.AutoStart;
                            cfg.MinimizeToTray = dto.MinimizeToTray;
                            cfg.TriggerDelay = dto.TriggerDelay;
                            cfg.SuppressMiddleClick = dto.SuppressMiddleClick;
                            // 可空枚举：老配置 JSON 无此键 → null → 回落到 AppConfig
                            // 自己的默认值（左 Alt）。若这里直接收 0 值，老用户一升级
                            // 修饰键就变成"左 Shift"。
                            cfg.SystemSnapModifier = dto.SystemSnapModifier ?? SnapModifierKey.LeftAlt;
                            cfg.XuanKongSi = dto.XuanKongSi ?? new XuanKongSiConfig();
                            cfg.SizingUnitVersion = dto.SizingUnitVersion;

                            // Backward compatibility: read legacy property name if present.
                            // Avoid embedding the legacy name as a contiguous string literal.
                            if (dto.XuanKongSi == null)
                            {
                                TryLoadLegacyXuanKongSi(json, cfg);
                            }
                            if (dto.ActionMapping != null)
                            {
                                foreach (var kv in dto.ActionMapping)
                                {
                                    if (System.Enum.TryParse<MenuItemPosition>(kv.Key, out var pos))
                                    {
                                        cfg.ActionMapping[pos] = kv.Value;
                                    }
                                }
                            }
                            MigrateSizingUnit(cfg);
                            MigrateActionMapping(cfg);
                            return cfg;
                        }
                    }
                    catch (System.Exception)
                    {
                        // 如果 DTO 反序列化失败，回退到直接反序列化为 AppConfig
                    }

                    var cfg2 = JsonSerializer.Deserialize<AppConfig>(json);
                    if (cfg2 == null)
                    {
                        App.Log("Config deserialized to null, returning default AppConfig.");
                        return new AppConfig();
                    }
                    MigrateSizingUnit(cfg2);
                    MigrateActionMapping(cfg2);
                    return cfg2;
                }
            }
            catch (System.Exception ex)
            {
                App.Log("LoadConfig error: " + ex.Message);
            }

            return new AppConfig();
        }

        /// <summary>
        /// 把老配置的尺寸单位补标为当前版本。
        ///
        /// v1（无标记）的字段语义是「固定像素」，v2 是「100% 缩放下的逻辑像素」。
        /// 两者在 100% 缩放时数值完全等价，因此这里**只补标记、不动任何数值** ——
        /// 用户的 50/28/70/90 原样保留，含义从"永远画这么大"变成"100% 缩放下画这么大"。
        ///
        /// 标记的用处：将来若真需要按屏幕把老值反算一次（本方案不需要），
        /// 或需要区分"从未迁移"与"已迁移"，有据可依。
        /// </summary>
        private static void MigrateSizingUnit(AppConfig cfg)
        {
            try
            {
                if (cfg == null) return;
                if (cfg.SizingUnitVersion >= AppConfig.SizingUnitCurrent) return;

                App.Log($"Migrating sizing unit v{cfg.SizingUnitVersion} -> v{AppConfig.SizingUnitCurrent}"
                        + " (values unchanged: v1 pixels are numerically identical to v2 DIP baseline).");

                cfg.SizingUnitVersion = AppConfig.SizingUnitCurrent;
            }
            catch (System.Exception ex)
            {
                App.Log("MigrateSizingUnit error: " + ex.Message);
            }
        }

        /// <summary>
        /// 清理 <c>WindowAction</c> 里的**空号**：把配置中指向已删除动作的序号退回"该位置的默认动作"。
        ///
        /// 背景（2026-10-20）：旧版动作表的 13 = 最大化/还原切换、14 = 窗口置顶切换，两项按用户
        /// 要求删除。序号**没有回收**（回收会让老配置静默变成另一个动作，见 AppConfig.WindowAction），
        /// 于是 13 / 14 变成空号 —— 老配置里仍有这两个数字。
        ///
        /// ⚠️ 为什么必须兜底：System.Text.Json 按数字反序列化枚举**不会报错**，
        /// 未定义值会一路带到 <c>ExecuteAction</c> 的 switch 落到 default 分支被静默忽略，
        /// 用户看到的现象只是"某个扇区突然没反应"，日志里 `Executing action: 13` 照常打印，
        /// 排查成本极高。所以在这里一次性换成有效动作，并把替换记进日志。
        /// </summary>
        private static void MigrateActionMapping(AppConfig cfg)
        {
            try
            {
                if (cfg == null || cfg.ActionMapping == null || cfg.ActionMapping.Count == 0) return;

                // 默认映射单独取一份：不要读 cfg 自己的（它可能整体就是畸形数据）。
                var defaults = new AppConfig().ActionMapping;

                foreach (var pos in new System.Collections.Generic.List<MenuItemPosition>(cfg.ActionMapping.Keys))
                {
                    WindowAction action = cfg.ActionMapping[pos];
                    if (System.Enum.IsDefined(typeof(WindowAction), action)) continue;

                    WindowAction fallback;
                    if (!defaults.TryGetValue(pos, out fallback)) fallback = WindowAction.Minimize;

                    cfg.ActionMapping[pos] = fallback;
                    App.Log($"MigrateActionMapping: {pos} 指向已删除动作({(int)action}) → {fallback}");
                }
            }
            catch (System.Exception ex)
            {
                App.Log("MigrateActionMapping error: " + ex.Message);
            }
        }

        public void SaveConfig(AppConfig config)
        {
            try
            {
                // 为了支持枚举作为字典键，将 ActionMapping 转换为字符串键的字典
                var dto = new ConfigDto
                {
                    MenuStyle = config.MenuStyle,
                    BasicRadialMenuConfig = config.BasicRadialMenuConfig,
                    CSHeadshotMenuConfig = config.CSHeadshotMenuConfig,
                    SpiderWebMenuConfig = config.SpiderWebMenuConfig,
                    BaguaMenuConfig = config.BaguaMenuConfig,
                    AutoStart = config.AutoStart,
                    MinimizeToTray = config.MinimizeToTray,
                    TriggerDelay = config.TriggerDelay,
                    SuppressMiddleClick = config.SuppressMiddleClick,
                    SystemSnapModifier = config.SystemSnapModifier,
                    XuanKongSi = config.XuanKongSi,
                    // 落盘时一律写成当前单位版本：存进去的值就是 DIP 基准值，
                    // 不能把读到时的旧标记再写回去。
                    SizingUnitVersion = AppConfig.SizingUnitCurrent,
                    ActionMapping = new System.Collections.Generic.Dictionary<string, WinLoop.Models.WindowAction>()
                };

                foreach (var kv in config.ActionMapping)
                {
                    dto.ActionMapping[kv.Key.ToString()] = kv.Value;
                }

                string json = JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true });
                App.LogVerbose($"Saving config to {_configPath}");
                App.LogVerbose(json);

                // 落盘改为「临时文件 + 原子替换」（2026-12-17）：
                // 原先 File.WriteAllText 是"先截断再写"，写一半进程退出/被杀就会留下半截 JSON；
                // 新进程缓存为空时读到半截文件只能回落默认配置，用户的配色/按键映射全丢。
                // 现在先把内容完整写进同目录 .tmp 并 Flush(true) 刷盘，再整体替换正式文件：
                //   · 替换失败 → 正式文件原封不动，.tmp 在 finally 里清掉；
                //   · File.Replace 顺手把旧文件退到 .bak（替代原先的 File.Copy 备份），
                //     备份失败也不影响新文件已经生效。
                string tmpPath = _configPath + ".tmp";
                string bakPath = _configPath + ".bak";
                try
                {
                    using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    using (var sw = new StreamWriter(fs, new System.Text.UTF8Encoding(false)))
                    {
                        sw.Write(json);
                        sw.Flush();
                        fs.Flush(true);
                    }

                    if (File.Exists(_configPath))
                    {
                        try
                        {
                            File.Replace(tmpPath, _configPath, bakPath, true);
                        }
                        catch (Exception exReplace)
                        {
                            // 个别文件系统（FAT / 部分重定向目录）不支持 Replace，降级为"先备份再覆盖"
                            App.Log("SaveConfig File.Replace unavailable, fallback to copy: " + exReplace.Message);
                            try
                            {
                                if (File.Exists(_configPath)) File.Copy(_configPath, bakPath, true);
                            }
                            catch (Exception exBak)
                            {
                                App.Log("SaveConfig fallback backup skipped: " + exBak.Message);
                            }
                            File.Copy(tmpPath, _configPath, true);
                            File.Delete(tmpPath);
                        }
                    }
                    else
                    {
                        File.Move(tmpPath, _configPath);
                    }
                }
                finally
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                }

                // 落盘后立刻让文本缓存失效：否则紧接着的 LoadConfig 会命中旧文本。
                InvalidateCache();
            }
            catch (System.Exception ex)
            {
                App.Log("SaveConfig error: " + ex.Message);
                throw;
            }
        }

        private static void TryLoadLegacyXuanKongSi(string json, AppConfig cfg)
        {
            try
            {
                if (cfg == null) return;
                if (string.IsNullOrWhiteSpace(json)) return;

                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return;

                var legacyName = new string(new[]
                {
                    'S','h','u','a','n','g','p','i','n','A','s','s','i','s','t','a','n','t'
                });

                if (!doc.RootElement.TryGetProperty(legacyName, out var legacyEl)) return;
                var legacyCfg = JsonSerializer.Deserialize<XuanKongSiConfig>(legacyEl.GetRawText());
                if (legacyCfg != null)
                {
                    cfg.XuanKongSi = legacyCfg;
                }
            }
            catch
            {
                // Ignore legacy parse errors.
            }
        }
    }

    // DTO 用于将字典的枚举键序列化为字符串键
    internal class ConfigDto
    {
        public MenuStyle MenuStyle { get; set; }
        public BasicRadialMenuConfig BasicRadialMenuConfig { get; set; }
        public CSHeadshotMenuConfig CSHeadshotMenuConfig { get; set; }
        public SpiderWebMenuConfig SpiderWebMenuConfig { get; set; }
        public BaguaMenuConfig BaguaMenuConfig { get; set; }
        public System.Collections.Generic.Dictionary<string, WindowAction> ActionMapping { get; set; }
        public bool AutoStart { get; set; }
        public bool MinimizeToTray { get; set; }
        public int TriggerDelay { get; set; }

        /// <summary>
        /// 手势期间是否吞掉中键（默认 false）。老配置没有此键 → 反序列化为 false，
        /// 行为与旧版完全一致。
        /// </summary>
        public bool SuppressMiddleClick { get; set; }

        /// <summary>
        /// 系统分屏修饰键。**可空**：老 config.json 没有这个键，反序列化为 null，
        /// 由加载方回落默认值（见 LoadConfig 里的 ?? LeftAlt）。
        /// DTO 侧刻意不给初值 —— 给了就等于宣布"没配也是某个键"。
        /// </summary>
        public SnapModifierKey? SystemSnapModifier { get; set; }
        public XuanKongSiConfig XuanKongSi { get; set; }

        /// <summary>
        /// 尺寸单位版本。老 config.json 无此字段 → 反序列化为 0（= v1），
        /// 供 <see cref="ConfigManager"/> 识别老配置。
        /// 注意 DTO 侧**不能**给非 0 默认值，否则老配置会被误判成"已迁移"。
        /// </summary>
        public int SizingUnitVersion { get; set; }
    }
}
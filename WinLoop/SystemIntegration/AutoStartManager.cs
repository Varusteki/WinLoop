using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using Microsoft.Win32;

namespace WinLoop.SystemIntegration
{
    /// <summary>
    /// 管理 Windows 开机自启动（HKCU\...\Run）。
    /// </summary>
    public class AutoStartManager
    {
        private const string AppName = "WinLoop";
        private const string RegistryKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

        /// <summary>
        /// 取当前程序的 exe 完整路径。
        ///
        /// ⚠️ 不要用 <c>Location.Replace(".dll", ".exe")</c>：那是全文替换，
        /// 安装目录里若含 ".dll" 字样会把目录名一起改掉。只处理结尾。
        /// </summary>
        private static string GetExecutablePath()
        {
            try
            {
                string location = Assembly.GetExecutingAssembly().Location;
                if (!string.IsNullOrEmpty(location))
                {
                    if (location.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    {
                        return location.Substring(0, location.Length - 4) + ".exe";
                    }
                    return location;
                }
            }
            catch
            {
                // 单文件发布等场景下 Location 可能抛异常/为空，走下面的兜底
            }

            try
            {
                return Process.GetCurrentProcess().MainModule.FileName;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 给路径加引号。
        ///
        /// Run 键的值会被当作命令行交给 CreateProcess，**路径含空格时必须加引号**：
        /// 未加引号时 CreateProcess 会先尝试更短的解释（如 <c>C:\Program.exe</c>），
        /// 该文件若存在就会被抢先执行 —— 经典的 unquoted path 提权面，
        /// 也是部分安全软件重点拦截的行为。安装默认目录必然含空格。
        /// </summary>
        private static string QuotePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return path;

            path = path.Trim();
            if (path.Length >= 2 && path[0] == '"' && path[path.Length - 1] == '"')
            {
                return path;   // 已带引号
            }
            return "\"" + path + "\"";
        }

        /// <summary>
        /// 去掉首尾引号。兼容旧版本写入的未加引号值。
        /// <para>
        /// 注：这里假定注册表值里**只有 exe 路径、没有命令行参数**（本项目一直如此）。
        /// 将来若要追加启动参数，需要改成只剥离第一段引号。
        /// </para>
        /// </summary>
        private static string UnquotePath(string value)
        {
            if (string.IsNullOrEmpty(value)) return value;
            return value.Trim().Trim('"').Trim();
        }

        /// <summary>
        /// 检查是否已设置开机自启动（路径需与当前程序一致）。
        /// </summary>
        public static bool IsAutoStartEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, false))
                {
                    if (key == null) return false;

                    var value = key.GetValue(AppName) as string;
                    if (string.IsNullOrEmpty(value)) return false;

                    // 验证路径是否与当前程序路径一致
                    string currentPath = GetExecutablePath();
                    if (string.IsNullOrEmpty(currentPath)) return false;

                    return string.Equals(UnquotePath(value), currentPath, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (Exception ex)
            {
                LogError($"IsAutoStartEnabled error: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 启用开机自启动。写入的是**带引号**的路径，见 <see cref="QuotePath"/>。
        /// </summary>
        public static bool EnableAutoStart()
        {
            try
            {
                string exePath = GetExecutablePath();
                if (string.IsNullOrEmpty(exePath))
                {
                    LogError("Cannot resolve executable path");
                    return false;
                }

                if (!File.Exists(exePath))
                {
                    LogError($"Executable not found: {exePath}");
                    return false;
                }

                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, true))
                {
                    if (key == null)
                    {
                        LogError("Failed to open registry key");
                        return false;
                    }

                    key.SetValue(AppName, QuotePath(exePath), RegistryValueKind.String);
                    LogInfo($"Auto-start enabled: {QuotePath(exePath)}");
                    return true;
                }
            }
            catch (Exception ex)
            {
                LogError($"EnableAutoStart error: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 禁用开机自启动。
        /// </summary>
        public static bool DisableAutoStart()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, true))
                {
                    if (key == null) return true; // 注册表项不存在，视为成功

                    var value = key.GetValue(AppName);
                    if (value != null)
                    {
                        key.DeleteValue(AppName, false);
                        LogInfo("Auto-start disabled");
                    }

                    return true;
                }
            }
            catch (Exception ex)
            {
                LogError($"DisableAutoStart error: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 根据配置设置自启动状态。
        /// </summary>
        public static void ApplyAutoStartSetting(bool enable)
        {
            if (enable)
            {
                if (!IsAutoStartEnabled())
                {
                    EnableAutoStart();
                }
                else
                {
                    // 迁移：V1.1 之前写入的是未加引号的路径，这里静默改写一次
                    EnsureQuotedValue();
                }
                return;
            }

            // 关闭：**不能**先看 IsAutoStartEnabled() —— 它要求注册表路径与当前 exe 完全一致；
            // 程序换过安装目录 / 升级换路径后，旧值虽然还在 Run 里，IsAutoStartEnabled 却返回 false，
            // 于是旧的启动项永远清不掉（开机仍会尝试拉起旧程序）。
            // 关闭时直接按值名删除，DisableAutoStart 在值不存在时本身就是无操作、返回成功。
            DisableAutoStart();
        }

        /// <summary>
        /// 已启用但值没有引号时，补写一次带引号的值。
        /// 只在启动/保存设置时调用，不参与热路径。
        /// </summary>
        private static void EnsureQuotedValue()
        {
            try
            {
                string exePath = GetExecutablePath();
                if (string.IsNullOrEmpty(exePath)) return;

                string quoted = QuotePath(exePath);

                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, true))
                {
                    if (key == null) return;

                    var raw = key.GetValue(AppName) as string;
                    if (raw == null) return;
                    if (string.Equals(raw, quoted, StringComparison.Ordinal)) return;   // 已是规范形式

                    key.SetValue(AppName, quoted, RegistryValueKind.String);
                    LogInfo($"Auto-start path re-quoted: {quoted}");
                }
            }
            catch (Exception ex)
            {
                LogError($"EnsureQuotedValue error: {ex.Message}");
            }
        }

        // ---------- 日志 ----------
        // 统一走 App.Log：它带锁、带缓冲、带轮转。
        // 这里以前是自己 File.AppendAllText(log.txt)，与主日志并发写会互相抛
        // IOException 且被吞掉（日志静默丢失），也不参与轮转。
        private static void LogInfo(string message)
        {
            App.Log("[AutoStart] " + message);
        }

        private static void LogError(string message)
        {
            App.Log("[AutoStart] ERROR: " + message);
        }
    }
}

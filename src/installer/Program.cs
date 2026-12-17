using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Windows.Forms;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Log("start args=" + string.Join(" ", args));
        var quiet = args.Any(value => string.Equals(value, "/quiet", StringComparison.OrdinalIgnoreCase));
        string tempFile = null;
        try
        {
            var installRoot = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            Log("base=" + installRoot);
            var hostExe = Path.Combine(installRoot, "FFmpegFreeUI.exe");
            if (!File.Exists(hostExe))
            {
                Log("host missing: " + hostExe);
                return Fail(quiet, "请把安装器放到 FFmpegFreeUI.exe 同目录后运行。", 2);
            }

            if (IsHostRunning())
            {
                Log("host running");
                return Fail(quiet, "FFmpegFreeUI 正在运行，请先退出 FFmpegFreeUI，再双击安装器。", 3);
            }

            var pluginDir = Path.Combine(installRoot, "Plugin");
            Directory.CreateDirectory(pluginDir);
            var targetFile = Path.Combine(pluginDir, "VmafxBridge.3fui.dll");
            tempFile = targetFile + ".tmp-" + Guid.NewGuid().ToString("N");

            Log("extract resource");
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("VmafxBridge.3fui.dll"))
            {
                if (stream is null) throw new InvalidOperationException("安装器内缺少 VmafxBridge.3fui.dll。");
                using (var file = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.CopyTo(file);
                }
            }
            Log("move target");
            File.Move(tempFile, targetFile, true);
            Log("installed: " + targetFile);

            // 单文件模式优先使用内嵌运行时；旧目录包改名保留，避免被插件继续优先加载。
            var legacyDir = Path.Combine(pluginDir, "VmafxBridge");
            var legacyNote = "";
            if (Directory.Exists(legacyDir))
            {
                var backupDir = legacyDir + ".legacy-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                try
                {
                    Directory.Move(legacyDir, backupDir);
                    legacyNote = Environment.NewLine + Environment.NewLine + "旧目录包已改名为：" + Environment.NewLine + backupDir;
                }
                catch
                {
                    legacyNote = Environment.NewLine + Environment.NewLine + "旧目录包未能改名，插件会继续优先使用旧目录。";
                }
            }

            if (!quiet)
            {
                MessageBox.Show(
                    "VMAFx 插件安装完成。" + Environment.NewLine + Environment.NewLine +
                    "已写入：" + Environment.NewLine + targetFile + legacyNote + Environment.NewLine + Environment.NewLine +
                    "安装器关闭后会清理自身；不写注册表。",
                    "VMAFx 插件安装器",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }

            var noDelete = args.Any(value => string.Equals(value, "/nodel", StringComparison.OrdinalIgnoreCase));

            var self = Environment.ProcessPath;
            var cleanupTarget = "";
            if (!noDelete && !string.IsNullOrEmpty(self) && File.Exists(self))
            {
                try
                {
                    // 运行中的 exe 不能直接删除，但可以在同卷改名；优先挪到临时目录，
                    // 安装目录立即变干净，随后由延迟清理脚本删除退役文件。
                    string retired;
                    try
                    {
                        retired = Path.Combine(Path.GetTempPath(), "VmafxBridge-Installer-" +
                            Guid.NewGuid().ToString("N") + ".old");
                        File.Move(self, retired);
                    }
                    catch
                    {
                        // 同卷移动失败时，尝试在原地改名；若仍失败则放弃自删除（安装本身已成功）。
                        retired = self + ".old-" + Guid.NewGuid().ToString("N");
                        try { File.Move(self, retired); } catch { retired = ""; }
                    }
                    if (!string.IsNullOrEmpty(retired))
                    {
                        try { File.SetAttributes(retired, FileAttributes.Hidden); } catch { }
                        cleanupTarget = retired;
                        Log("retired=" + retired);
                    }
                    else
                    {
                        Log("self-delete skipped: could not retire running installer");
                    }
                }
                catch (Exception ex)
                {
                    Log("retire failed: " + ex.Message);
                }
            }

            if (!string.IsNullOrEmpty(cleanupTarget))
            {
                ScheduleDelete(cleanupTarget);
                Log("scheduled self delete of " + cleanupTarget);
            }
            else
            {
                Log("self-delete disabled (/nodel) or installer could not be retired");
            }

            FlushAndLogInstallerLog("install complete, exit=0");
            return 0;
        }
        catch (Exception ex)
        {
            Log("exception: " + ex);
            try
            {
                if (!string.IsNullOrEmpty(tempFile) && File.Exists(tempFile)) File.Delete(tempFile);
            }
            catch
            {
            }
            return Fail(quiet, "安装失败：" + ex.Message, 1);
        }
    }

    private static bool IsHostRunning()
    {
        var processes = Process.GetProcessesByName("FFmpegFreeUI");
        try
        {
            return processes.Length > 0;
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    private static int Fail(bool quiet, string message, int code)
    {
        Log("fail code=" + code + " message=" + message);
        if (!quiet)
        {
            MessageBox.Show(message, "VMAFx 插件安装器", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        return code;
    }

    private static readonly object LogLock = new object();
    private static readonly string LogPath = Path.Combine(
        Path.GetTempPath(),
        "VmafxBridge-Installer-" + Guid.NewGuid().ToString("N") + ".log");

    private static void Log(string message)
    {
        try
        {
            var line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + message;
            lock (LogLock)
            {
                File.AppendAllText(LogPath, line + Environment.NewLine);
            }
        }
        catch
        {
            // 日志写入失败不应阻断安装。
        }
    }

    private static void FlushAndLogInstallerLog(string message)
    {
        try
        {
            var envPath = Environment.GetEnvironmentVariable("VMAFX_INSTALLER_LOG");
            if (!string.IsNullOrEmpty(envPath))
            {
                File.AppendAllText(envPath, message + Environment.NewLine);
            }
        }
        catch
        {
        }
    }

    private static void ScheduleDelete(string path)
    {
        if (string.IsNullOrEmpty(path)) return;

        // 优先用临时 PowerShell 脚本重试删除；不写注册表，也不依赖登录。
        if (TrySchedulePowerShellCleanup(path)) return;

        // PowerShell 不可用时退回 cmd；仍然只清理这一次的隐藏临时文件。
        ScheduleCmdDelete(path);
    }

    private static bool TrySchedulePowerShellCleanup(string path)
    {
        var directories = new[]
        {
            AppContext.BaseDirectory,
            Path.GetTempPath(),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        };
        var powershell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            @"WindowsPowerShell\v1.0\powershell.exe");
        if (!File.Exists(powershell)) powershell = "powershell.exe";

        foreach (var directory in directories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string script = null;
            try
            {
                if (string.IsNullOrWhiteSpace(directory)) continue;
                Directory.CreateDirectory(directory);
                script = Path.Combine(directory,
                    "VmafxBridge-cleanup-" + Guid.NewGuid().ToString("N") + ".ps1");
                File.WriteAllText(script, CleanupScript, new UTF8Encoding(true));
                try { File.SetAttributes(script, FileAttributes.Hidden); } catch { }

                var startInfo = new ProcessStartInfo
                {
                    FileName = powershell,
                    Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" +
                                script + "\" -Target \"" + path + "\"",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                var child = Process.Start(startInfo);
                Log("cleanup helper pid=" + (child is null ? "null" : child.Id.ToString()));
                Log("cleanup helper=" + script);
                Log("cleanup target=" + path);
                return true;
            }
            catch (Exception ex)
            {
                Log("powershell cleanup unavailable in " + directory + ": " + ex.Message);
                try
                {
                    if (!string.IsNullOrEmpty(script) && File.Exists(script)) File.Delete(script);
                }
                catch
                {
                }
            }
        }
        return false;
    }

    private const string CleanupScript = """
param([Parameter(Mandatory=$true)][string]$Target)
for ($i = 0; $i -lt 180; $i++) {
    try {
        if (Test-Path -LiteralPath $Target) {
            try { (Get-Item -LiteralPath $Target -Force).Attributes = [System.IO.FileAttributes]::Normal } catch {}
            Remove-Item -LiteralPath $Target -Force -ErrorAction Stop
        }
        break
    } catch {
        Start-Sleep -Milliseconds 500
    }
}
Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
""";

    private static void ScheduleCmdDelete(string path)
    {
        try
        {
            var logPath = Environment.GetEnvironmentVariable("VMAFX_INSTALLER_LOG");
            var redirect = string.IsNullOrEmpty(logPath) ? "" : " >> \"" + logPath + "\" 2>&1";
            var command = "ping 127.0.0.1 -n 15 >nul & echo cleanup-start" + redirect +
                          " & del /f /q /a \"" + path + "\"" + redirect +
                          " & echo cleanup-done" + redirect;
            Log("cmd cleanup=" + command);
            var startInfo = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                Arguments = "/c " + command,
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            var child = Process.Start(startInfo);
            Log("cmd cleanup pid=" + (child is null ? "null" : child.Id.ToString()));
        }
        catch (Exception ex)
        {
            Log("cmd cleanup exception: " + ex);
        }
    }
}

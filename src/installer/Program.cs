using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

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
                    "安装器关闭后会自动删除自身。",
                    "VMAFx 插件安装器",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }

            var self = Environment.ProcessPath;
            var cleanupTarget = self;
            if (!string.IsNullOrEmpty(self))
            {
                try
                {
                    // 运行中的 exe 不能直接删除，但可以在同卷改名；优先挪到临时目录，安装目录立即变干净。
                    string retired;
                    try
                    {
                        retired = Path.Combine(Path.GetTempPath(), "VmafxBridge-Installer-" +
                            Guid.NewGuid().ToString("N") + ".old");
                        File.Move(self, retired);
                    }
                    catch
                    {
                        retired = self + ".old-" + Guid.NewGuid().ToString("N");
                        File.Move(self, retired);
                    }
                    try { File.SetAttributes(retired, FileAttributes.Hidden); } catch { }
                    cleanupTarget = retired;
                    RegisterCleanupOnNextLogon(retired);
                    Log("retired=" + retired);
                }
                catch (Exception ex)
                {
                    Log("retire failed: " + ex.Message);
                }
            }
            ScheduleDelete(cleanupTarget);
            Log("scheduled self delete");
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

    private static void Log(string message)
    {
        try
        {
            var path = Environment.GetEnvironmentVariable("VMAFX_INSTALLER_LOG");
            if (string.IsNullOrEmpty(path)) return;
            File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss.fff") + " " + message + Environment.NewLine);
        }
        catch
        {
        }
    }

    private static void RegisterCleanupOnNextLogon(string path)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\RunOnce");
            key?.SetValue("VmafxBridgeInstallerCleanup",
                "cmd /c attrib -h \"" + path + "\" & del /f /q \"" + path + "\"");
        }
        catch
        {
            // 只登录清理是兜底，不成功不影响安装。
        }
    }

    private static void ScheduleDelete(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path)) return;

            var logPath = Environment.GetEnvironmentVariable("VMAFX_INSTALLER_LOG");
            var redirect = string.IsNullOrEmpty(logPath) ? "" : " >> \"" + logPath + "\" 2>&1";
            var command = "ping 127.0.0.1 -n 5 >nul & echo cleanup-start" + redirect +
                          " & attrib +h \"" + path + "\"" + redirect +
                          " & del /f /q /a:h \"" + path + "\"" + redirect +
                          " & echo del-error=%errorlevel%" + redirect +
                          " & echo cleanup-done" + redirect;
            Log("cleanup target=" + path);
            Log("cleanup=" + command);
            var startInfo = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                Arguments = "/c " + command,
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            try
            {
                var child = Process.Start(startInfo);
                Log("cleanup pid=" + (child is null ? "null" : child.Id.ToString()));
            }
            catch (Exception ex)
            {
                Log("cleanup exception=" + ex);
            }
        }
        catch
        {
            // 自删除失败不影响插件安装结果。
        }
    }
}

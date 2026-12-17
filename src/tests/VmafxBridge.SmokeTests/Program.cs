using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Windows.Forms;

// Run against the built DLL, not copied implementations. Separate processes isolate
// the plugin's cached paths without touching the user's real settings or runtime.
internal static class Program
{
    private const BindingFlags StaticMembers = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 3 && args[0] == "--worker")
            {
                RunWorker(Path.GetFullPath(args[1]), bool.Parse(args[2]));
                return 0;
            }
            if (args.Length is < 1 or > 2)
            {
                Console.Error.WriteLine("Usage: dotnet run --project src/tests/VmafxBridge.SmokeTests -- <built VmafxBridge.dll> [dependency directory]");
                return 2;
            }

            var source = Path.GetFullPath(args[0]);
            var dependencyDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                Path.GetDirectoryName(source)!
            };
            if (args.Length == 2)
                dependencyDirectories.Add(Path.GetFullPath(args[1]));
            var root = Path.Combine(AppContext.BaseDirectory, "vmafx-smoke-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var plugin = Path.Combine(root, "VmafxBridge.dll");
                File.Copy(source, plugin);
                foreach (var dependency in dependencyDirectories.SelectMany(directory =>
                             Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.dll") : Array.Empty<string>())
                         .Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (string.Equals(Path.GetFileName(dependency), "VmafxBridge.dll", StringComparison.OrdinalIgnoreCase))
                        continue;
                    File.Copy(dependency, Path.Combine(root, Path.GetFileName(dependency)), overwrite: true);
                }
                RunIsolated(plugin, false);
                Directory.CreateDirectory(Path.Combine(root, "VmafxBridge-Portable"));
                RunIsolated(plugin, true);
            }
            finally
            {
                // Only the unique directory created by this invocation is removed.
                Directory.Delete(root, true);
            }
            Console.WriteLine("PASS: default/portable paths, settings, logs, archive cleanup, error messages and Auto VMAF resolution boundaries");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void RunIsolated(string plugin, bool portable)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--worker");
        start.ArgumentList.Add(plugin);
        start.ArgumentList.Add(portable.ToString());
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start test worker");
        if (!process.WaitForExit(120_000))
        {
            process.Kill(true);
            process.WaitForExit();
            throw new TimeoutException("Plugin smoke worker exceeded 120 seconds");
        }
        Require(process.ExitCode == 0, $"Worker failed (portable={portable}, exit={process.ExitCode})");
    }

    private static void RunWorker(string plugin, bool portable)
    {
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            var dependency = Path.Combine(Path.GetDirectoryName(plugin)!, name.Name + ".dll");
            return File.Exists(dependency) ? context.LoadFromAssemblyPath(dependency) : null;
        };
        var assembly = Assembly.LoadFrom(plugin);
        Type Module(string name) => assembly.GetType("VmafxBridge." + name, true)!;
        var paths = Module("BridgePaths");
        var expected = portable
            ? Path.Combine(Path.GetDirectoryName(plugin)!, "VmafxBridge-Portable")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VmafxBridge");
        Parallel.For(0, 32, _ =>
        {
            Require((bool)paths.GetProperty("IsPortableMode")!.GetValue(null)! == portable, "Concurrent path initialization returned incorrect mode");
            Require(string.Equals((string)paths.GetProperty("DataDirectory")!.GetValue(null)!, expected, StringComparison.OrdinalIgnoreCase), "Concurrent path initialization returned incorrect directory");
        });
        var actualMode = (bool)paths.GetProperty("IsPortableMode")!.GetValue(null)!;
        var data = (string)paths.GetProperty("DataDirectory")!.GetValue(null)!;
        Require(actualMode == portable, "Incorrect portable mode");
        Require(string.Equals(data, expected, StringComparison.OrdinalIgnoreCase), "Incorrect data directory: " + data);
        if (!portable)
        {
            Console.WriteLine("PASS: default paths (read-only)");
            return;
        }

        var settings = Module("BridgeSettings");
        var state = settings.GetProperty("实例对象")!.GetValue(null)!;
        state.GetType().GetProperty("质量评测页面状态")!.SetValue(state, "{\"smoke\":true}");
        settings.GetMethod("后台保存设置")!.Invoke(null, null);
        Require(File.ReadAllText(Path.Combine(data, "quality-ui.json")).Contains("smoke"), "Settings not saved in portable directory");

        foreach (var (module, file) in new[] { ("ScorerLog", "scorer.log"), ("PluginLog", "plugin.log") })
        {
            Module(module).GetMethod("Write", StaticMembers)!.Invoke(null, new object?[] { "ERROR", "portable-smoke", null, "SmokeTests" });
            Require(File.ReadAllText(Path.Combine(data, file)).Contains("portable-smoke"), module + " did not use portable directory");
        }

        var rotationLog = Path.Combine(data, "rotation-smoke.log");
        File.WriteAllText(rotationLog + ".1", "previous");
        File.WriteAllText(rotationLog + ".2", "older");
        File.WriteAllText(rotationLog + ".3", "expired");
        using (var file = File.Create(rotationLog)) file.SetLength(5 * 1024 * 1024 + 1);
        Module("ScorerLog").GetMethod("RotateIfNeeded", StaticMembers)!.Invoke(null, new object[] { rotationLog });
        Require(File.ReadAllText(rotationLog + ".2") == "previous" && File.ReadAllText(rotationLog + ".3") == "older", "Log history rotation lost or reordered history");
        Require(!File.Exists(rotationLog) && File.Exists(rotationLog + ".1"), "Active log did not rotate");

        TestBackendPolicy(assembly);
        TestAutoVmafResolution(assembly);
        TestHostPopupLayoutFallback(assembly);
        TestHostPopupLayoutAgainstCurrentLakeUi(assembly);
        TestArchiveCleanup(Module("ScorerRun"), data);
        TestErrorMessages(Module("PluginErrorMessages"));
        TestFfmpegResolution(Module("ScorerRun"), data);
        // If an archive is embedded, verify the actual extraction path too.
        if (assembly.GetManifestResourceNames().Any(n => n is "VmafxBridge.Runtime.zip" or "VmafxBridge.Runtime.7z"))
        {
            var runtime = (string)Module("ScorerRun").GetMethod("ExtractEmbeddedRuntime", StaticMembers)!.Invoke(null, null)!;
            Require(runtime.StartsWith(data + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "Runtime escaped portable directory: " + runtime);
            Require(File.Exists(Path.Combine(runtime, "vmafx-score.exe")), "Embedded scorer was not extracted");
            var cudaScorer = Path.Combine(runtime, "cuda", "vmafx-score-cuda-zc.exe");
            if (File.Exists(cudaScorer))
            {
                foreach (var file in new[] { "vmafx-score-cuda.exe", "libvmafx-1.dll", "libvmaf-3.dll", "libzimg-2.dll", "libgcc_s_seh-1.dll", "libstdc++-6.dll", "libwinpthread-1.dll" })
                    Require(File.Exists(Path.Combine(runtime, "cuda", file)), "Embedded CUDA runtime is incomplete: " + file);
            }
            var syclScorer = Path.Combine(runtime, "sycl", "vmafx-score-sycl.exe");
            if (File.Exists(syclScorer))
            {
                foreach (var file in new[] { "sycl9.dll", "ur_loader_shared.dll", "ur_adapter_level_zero.dll", "tbb12.dll", "umf.dll", "ze_loader.dll", "libmmd.dll", "libhwloc-15.dll", "MSVCP140.dll", "VCRUNTIME140.dll", "VCRUNTIME140_1.dll" })
                    Require(File.Exists(Path.Combine(runtime, "sycl", file)), "Embedded SYCL runtime is incomplete: " + file);
            }
            Console.WriteLine("PASS: embedded runtime extracted inside portable directory");
        }
        Console.WriteLine("PASS: portable settings/logs, archive cleanup, error classification and FFmpeg priority");
    }

    private static void TestBackendPolicy(Assembly assembly)
    {
        Type Module(string name) => assembly.GetType("VmafxBridge." + name, true)!;
        var scorer = Module("ScorerRun");
        var policy = Module("ScorerBackendPolicy");
        object? Invoke(Type type, string name, params object?[] arguments) =>
            type.GetMethod(name, StaticMembers)!.Invoke(null, arguments);
        var cpu = (string)scorer.GetField("BackendCpu", StaticMembers)!.GetRawConstantValue()!;
        var cuda = (string)scorer.GetField("BackendCuda", StaticMembers)!.GetRawConstantValue()!;
        var hip = (string)scorer.GetField("BackendHip", StaticMembers)!.GetRawConstantValue()!;
        var sycl = (string)scorer.GetField("BackendSycl", StaticMembers)!.GetRawConstantValue()!;
        var intelLowLoad = (string)scorer.GetField("BackendIntelLowLoad", StaticMembers)!.GetRawConstantValue()!;

        Require((string)Invoke(policy, "NormalizeSelection", "cpu-hwaccel")! == intelLowLoad, "Legacy Intel low-load backend value was not restored");
        Require((string)Invoke(policy, "NormalizeSelection", "核显低负载（Intel 硬解 + CPU 计算）")! == intelLowLoad, "Legacy Intel display value was not restored");
        Require((string)Invoke(policy, "NormalizeSelection", "4")! == intelLowLoad, "Persisted Intel low-load selection index was not restored");
        Require((int)Invoke(policy, "SelectionIndex", intelLowLoad)! == 4, "Intel low-load selection index changed");
        Require((string)Invoke(policy, "SelectionBackend", 3)! == sycl, "SYCL selection route changed");
        Require((string)Invoke(policy, "SelectionBackend", 2)! == hip, "HIP selection route changed");
        Require((string)Invoke(policy, "SelectionBackend", 1)! == cuda, "CUDA selection route changed");
        Require((bool)Invoke(policy, "UsesCpuScoring", intelLowLoad)!, "Intel low-load must use CPU scoring");
        Require(Path.GetFullPath((string)Invoke(scorer, "ScorerPathFor", intelLowLoad)!) ==
                Path.GetFullPath((string)Invoke(scorer, "ScorerPathFor", cpu)!), "Intel low-load did not route to the root CPU scorer");

        var lowLoadArgs = (System.Collections.IEnumerable)Invoke(policy, "BuildAccelerationArguments", intelLowLoad, 0, false, false)!;
        var lowLoad = lowLoadArgs.Cast<object>().Select(x => (string)x).ToArray();
        Require(lowLoad.SequenceEqual(new[] { "--gpu-off", "--hwaccel", "auto" }), "Intel low-load must force CPU scoring and auto hardware decode");
        var cpuArgs = ((System.Collections.IEnumerable)Invoke(policy, "BuildAccelerationArguments", cpu, 0, false, false)!).Cast<object>().Select(x => (string)x);
        Require(!cpuArgs.Any(), "CPU route unexpectedly changed its legacy argument strategy");
        var imageArgs = ((System.Collections.IEnumerable)Invoke(policy, "BuildAccelerationArguments", intelLowLoad, 0, true, false)!).Cast<object>().Select(x => (string)x);
        Require(imageArgs.SequenceEqual(new[] { "--gpu-off" }), "Image route must not pass a video hardware decoder");
        var syclArgs = ((System.Collections.IEnumerable)Invoke(policy, "BuildAccelerationArguments", sycl, 2, false, false)!).Cast<object>().Select(x => (string)x).ToArray();
        Require(syclArgs.SequenceEqual(new[] { "--device", "2" }), "SYCL must use one explicit --device index");
        var legacySyclArgs = ((System.Collections.IEnumerable)Invoke(policy, "BuildAccelerationArguments", sycl, 0, false, true)!).Cast<object>().ToArray();
        Require(legacySyclArgs.Length == 0, "Legacy SYCL default-device route must not remap an index");
        var cudaArgs = ((System.Collections.IEnumerable)Invoke(policy, "BuildAccelerationArguments", cuda, 1, false, false)!).Cast<object>().Select(x => (string)x).ToArray();
        Require(cudaArgs.SequenceEqual(new[] { "--device", "1", "--decode", "cuda", "--cuda-device", "1" }), "CUDA scoring/decode device args changed");
        var legacyCudaArgs = ((System.Collections.IEnumerable)Invoke(policy, "BuildAccelerationArguments", cuda, 1, false, true)!).Cast<object>().ToArray();
        Require(legacyCudaArgs.Length == 0, "Legacy CUDA fallback must not pass unsupported zero-copy device arguments");
        var hipArgs = ((System.Collections.IEnumerable)Invoke(policy, "BuildAccelerationArguments", hip, 1, true, false)!).Cast<object>().Select(x => (string)x).ToArray();
        Require(hipArgs.SequenceEqual(new[] { "--device", "1" }), "HIP device args changed");

        var start = new ProcessStartInfo("scorer.exe") { UseShellExecute = false };
        start.EnvironmentVariables["ONEAPI_DEVICE_SELECTOR"] = "level_zero:2";
        start.EnvironmentVariables["SYCL_DEVICE_FILTER"] = "opencl";
        start.EnvironmentVariables["CUDA_VISIBLE_DEVICES"] = "7";
        Invoke(scorer, "ConfigureScorerEnvironment", start, (string)Invoke(scorer, "ScorerPathFor", sycl)!);
        Invoke(policy, "ConfigureDeviceEnvironment", start, sycl, 2, false);
        Require(!start.EnvironmentVariables.ContainsKey("ONEAPI_DEVICE_SELECTOR"), "Inherited ONEAPI selector can remap --device");
        Require(!start.EnvironmentVariables.ContainsKey("SYCL_DEVICE_FILTER"), "Inherited SYCL filter can remap device enumeration");
        Require(start.EnvironmentVariables["SYCL_DEVICE_ALLOWLIST"] == "BackendName:level_zero", "SYCL Level Zero allowlist missing");
        var legacyStart = new ProcessStartInfo("scorer.exe") { UseShellExecute = false };
        legacyStart.EnvironmentVariables["ONEAPI_DEVICE_SELECTOR"] = "level_zero:2";
        Invoke(policy, "ConfigureDeviceEnvironment", legacyStart, sycl, 0, true);
        Require(!legacyStart.EnvironmentVariables.ContainsKey("ONEAPI_DEVICE_SELECTOR"), "Legacy selector should use verified default device without remapping");
        var legacyCudaStart = new ProcessStartInfo("scorer.exe") { UseShellExecute = false };
        legacyCudaStart.EnvironmentVariables["CUDA_VISIBLE_DEVICES"] = "7";
        Invoke(policy, "ConfigureDeviceEnvironment", legacyCudaStart, cuda, 1, true);
        Require(legacyCudaStart.EnvironmentVariables["CUDA_VISIBLE_DEVICES"] == "1", "Legacy CUDA fallback did not pin the selected GPU through CUDA_VISIBLE_DEVICES");

        var cudaSelectionRoot = Path.Combine(Path.GetTempPath(), "vmafx-cuda-selection-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cudaSelectionRoot);
        var legacyCudaPath = Path.Combine(cudaSelectionRoot, "vmafx-score-cuda.exe");
        File.WriteAllBytes(legacyCudaPath, Array.Empty<byte>());
        try
        {
            Invoke(scorer, "SelectCudaScorer", legacyCudaPath);
            Require(Path.GetFullPath((string)Invoke(scorer, "ScoringScorerPathFor", cuda)!) == Path.GetFullPath(legacyCudaPath),
                    "CUDA scoring did not retain the legacy scorer selected after a failed zero-copy probe");
            Require((bool)Invoke(scorer, "UsesLegacyDeviceSelection", cuda)!, "Legacy CUDA selection was not reflected in device-routing policy");
        }
        finally
        {
            Invoke(scorer, "SelectCudaScorer", new object?[] { null });
            Directory.Delete(cudaSelectionRoot, true);
        }

        var resultHint = (string)Invoke(policy, "ResultHint", intelLowLoad, cpu, "qsv", true)!;
        Require(resultHint.Contains("实际评分：CPU", StringComparison.Ordinal) && resultHint.Contains("Intel QSV 硬件解码", StringComparison.Ordinal),
                "Intel low-load result hint must show scoring and decode backends");
        var fallbackHint = (string)Invoke(policy, "ResultHint", intelLowLoad, cpu, "pipe", true)!;
        Require(fallbackHint.Contains("软件解码（pipe）", StringComparison.Ordinal) && fallbackHint.Contains("已回退软件解码", StringComparison.Ordinal),
                "Intel software decode fallback was not reported");
        Require(!(bool)Invoke(policy, "IsScoringFallback", intelLowLoad, cpu)!, "Expected CPU score was incorrectly reported as a backend fallback");
        Require((bool)Invoke(policy, "IsScoringFallback", sycl, cpu)!, "Actual CPU fallback from SYCL was not detected");

        object?[] parsedArgs = { "{\"backend\":\"sycl\",\"devices\":[{\"index\":2,\"name\":\"Intel GPU\",\"memory\":1024,\"runtime\":\"level_zero\"},{\"index\":2,\"name\":\"duplicate\"}]} ", null };
        var devices = (System.Collections.IEnumerable)Invoke(scorer, "ParseDeviceList", parsedArgs[0], parsedArgs[1])!;
        var device = devices.Cast<object>().Single();
        Require((int)device.GetType().GetProperty("Index")!.GetValue(device)! == 2, "SYCL device index parse failed");
        Require((string)device.GetType().GetProperty("Name")!.GetValue(device)! == "Intel GPU", "SYCL device metadata parse failed");
        Require((bool)Invoke(scorer, "IsLegacyDeviceListUnsupported", "{\"event\":\"error\",\"message\":\"unknown mode\"}", "")!,
                "Old scorer --list-devices capability was not recognized");
        Require(!(bool)Invoke(scorer, "IsLegacyDeviceListUnsupported", "{\"devices\":[]}", "")!, "A valid empty device list was mistaken for a legacy scorer");
        Console.WriteLine("PASS: backend routing, CUDA legacy fallback, CPU/Intel decode args, SYCL environment/device policy and actual-backend/decode hints");
    }

    private static void TestAutoVmafResolution(Assembly assembly)
    {
        var form = assembly.GetType("VmafxBridge.VmafxQualityForm", true)!;
        var itemType = assembly.GetType("VmafxBridge.VmafModelDisplayItem", true)!;
        var resolver = form.GetMethod("解析AutoVmaf模型", StaticMembers)!;
        var listType = typeof(List<>).MakeGenericType(itemType);
        var items = (System.Collections.IList)Activator.CreateInstance(listType)!;

        foreach (var is4K in new[] { false, true })
        {
            var item = Activator.CreateInstance(itemType)!;
            itemType.GetProperty("ModelValue")!.SetValue(item, "vmaf_v1.5.0");
            itemType.GetProperty("VersionLabel")!.SetValue(item, "V1");
            itemType.GetProperty("Is4K")!.SetValue(item, is4K);
            itemType.GetProperty("ViewingDistanceLabel")!.SetValue(item, is4K ? "1.5H" : "3H");
            items.Add(item);
        }

        var cases = new[]
        {
            (Width: 1920, Height: 1080, Is4K: false),
            (Width: 2560, Height: 1080, Is4K: false),
            (Width: 2560, Height: 1440, Is4K: false),
            (Width: 2561, Height: 1440, Is4K: true),
            (Width: 2560, Height: 1441, Is4K: true),
            (Width: 3440, Height: 1440, Is4K: true),
            (Width: 3840, Height: 1600, Is4K: true),
            (Width: 3840, Height: 2160, Is4K: true),
            (Width: 1440, Height: 2560, Is4K: false),
            (Width: 1441, Height: 2560, Is4K: true)
        };

        foreach (var item in cases)
        {
            object?[] arguments = { items, item.Width, item.Height, 30d, null, false };
            var selected = resolver.Invoke(null, arguments)!;
            var selectedIs4K = (bool)itemType.GetProperty("Is4K")!.GetValue(selected)!;
            Require(selectedIs4K == item.Is4K,
                    $"Auto VMAF resolution classification failed for {item.Width}x{item.Height}: expected Is4K={item.Is4K}, got {selectedIs4K}");
        }

        Console.WriteLine("PASS: Auto VMAF 4K thresholds on landscape, portrait and ultrawide dimensions");
    }

    private static void TestHostPopupLayoutFallback(Assembly assembly)
    {
        var layout = assembly.GetType("VmafxBridge.HostPopupLayout", true)!;
        var attach = layout.GetMethod("尝试附加宿主窗体样式", StaticMembers)!;
        using var window = new Form();
        using var panel = new Panel();
        window.Controls.Add(panel);
        var attached = (bool)attach.Invoke(null, new object[] { window, panel })!;
        Require(!attached, "Host popup adapter should safely fall back when running without the FFmpegFreeUI host");
        Console.WriteLine("PASS: popup layout fallback without a 3FUI host");
    }

    private static void TestHostPopupLayoutAgainstCurrentLakeUi(Assembly plugin)
    {
        var pluginDirectory = Path.GetDirectoryName(plugin.Location)!;
        var lakeUi = Assembly.LoadFrom(Path.Combine(pluginDirectory, "LakeUI.dll"));
        var styleType = lakeUi.GetType("LakeUI.ThisIsYourWindow", true)!;
        using var components = new System.ComponentModel.Container();
        var style = Activator.CreateInstance(styleType, new object[] { components })!;

        var hostAssembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("VmafxBridge.CurrentHostLayoutSmoke"), AssemblyBuilderAccess.Run);
        var hostBuilder = hostAssembly.DefineDynamicModule("Main").DefineType("FormMain_v6", TypeAttributes.Public, typeof(Form));
        var styleField = hostBuilder.DefineField("ThisIsYourWindow1", styleType, FieldAttributes.Public);
        var hostConstructor = hostBuilder.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, new[] { styleType });
        var il = hostConstructor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, typeof(Form).GetConstructor(Type.EmptyTypes)!);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, styleField);
        il.Emit(OpCodes.Ret);
        var hostForm = (Form)Activator.CreateInstance(hostBuilder.CreateType()!, new[] { style })!;
        styleType.GetMethod("Attach", new[] { typeof(Form) })!.Invoke(style, new object[] { hostForm });
        hostForm.Opacity = 0;
        hostForm.ShowInTaskbar = false;
        hostForm.Show();
        Application.DoEvents();

        var layout = plugin.GetType("VmafxBridge.HostPopupLayout", true)!;
        var attach = layout.GetMethod("尝试附加宿主窗体样式", StaticMembers)!;
        using var chart = new Form { Size = new System.Drawing.Size(640, 360) };
        using var panel = new Panel { Padding = new Padding(8, 9, 10, 24) };
        chart.Controls.Add(panel);

        try
        {
            var attachedForms = styleType.GetProperty("AttachedForms")!.GetValue(style)!;
            var attachedCount = (int)attachedForms.GetType().GetProperty("Count")!.GetValue(attachedForms)!;
            Require(attachedCount >= 1,
                    "Current LakeUI host style did not attach to the test main form");
            Require((bool)attach.Invoke(null, new object[] { chart, panel })!, "Popup adapter did not attach to the current LakeUI host style");
            Require(panel.Bounds == chart.DisplayRectangle, "Popup content did not follow the current host DisplayRectangle");
            Require(panel.Padding.Bottom >= 0, "Rounded-corner compensation produced negative content padding");

            chart.Padding = new Padding(7, 11, 13, 17);
            Application.DoEvents();
            Require(panel.Bounds == chart.DisplayRectangle, "Popup content did not resync after host PaddingChanged");
            Console.WriteLine("PASS: popup layout and lifecycle adapter against bundled LakeUI 5.601");
        }
        finally
        {
            chart.Dispose();
            hostForm.Close();
            hostForm.Dispose();
            components.Dispose();
        }
    }

    private static void TestArchiveCleanup(Type scorer, string data)
    {
        var extract = scorer.GetMethod("TryExtractRuntime", StaticMembers)!;
        var target = Path.Combine(data, "archive-tests");
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, true))
        using (var entry = new StreamWriter(archive.CreateEntry("vmafx-score.exe").Open()))
            entry.Write("smoke-only, not executable");
        var runtime = (string)extract.Invoke(null, new object[] { zip, target, "smoke" })!;
        Require(File.Exists(Path.Combine(runtime, "vmafx-score.exe")), "ZIP extraction failed");
        using var broken = new MemoryStream(new byte[] { 1, 2, 3 });
        Require((string)extract.Invoke(null, new object[] { broken, target, "broken" })! == "", "Malformed ZIP did not fail safely");
        Require(!Directory.GetDirectories(target, "extract-*").Any(), "Extraction temporary directory leaked");
    }

    private static void TestErrorMessages(Type errors)
    {
        var convert = errors.GetMethod("ToUserMessage", StaticMembers)!;
        var cases = new[]
        {
            (Raw: "Access denied", Context: "VMAF model", Expected: "权限"),
            (Raw: "operation timed out (timeout)", Context: "GPU", Expected: "时间过长"),
            (Raw: "Operation canceled", Context: "", Expected: "取消"),
            (Raw: "CUDA device initialization failed", Context: "VMAF model discovery", Expected: "GPU"),
            (Raw: "QSV hardware device initialization failed", Context: "VMAF Intel QSV/D3D11VA fallback", Expected: "Intel 硬件解码"),
            (Raw: "ffmpeg: Invalid data found when processing input", Context: "", Expected: "解码"),
            (Raw: "HDR/SDR transfer mismatch", Context: "VMAF model", Expected: "HDR 输入"),
            (Raw: "HDR model hdr_vmaf_v1.1.8 was not found", Context: "VMAF model preparation", Expected: "模型"),
            (Raw: "unsupported conversion_target", Context: "", Expected: "模型"),
            (Raw: "The system cannot find the file specified", Context: "ffmpeg launch", Expected: "启动"),
            (Raw: "unknown failure", Context: "GPU detection", Expected: "日志"),
            (Raw: "Unexpected failure at Engine.Run()", Context: "", Expected: "日志")
        };
        foreach (var item in cases)
        {
            var message = (string)convert.Invoke(null, new object[] { item.Raw, item.Context })!;
            Require(message.Contains(item.Expected, StringComparison.Ordinal), $"Wrong error category for '{item.Raw}' ({item.Context}): {message}");
            Require(!message.Contains("Engine.Run()", StringComparison.Ordinal), "Technical details leaked into user message");
        }
    }

    private static void TestFfmpegResolution(Type scorer, string data)
    {
        var root = Path.Combine(data, "ffmpeg-resolution");
        var envDir = Path.Combine(root, "environment");
        var pathDir = Path.Combine(root, "path");
        var hostDir = Path.Combine(root, "host");
        Directory.CreateDirectory(envDir);
        Directory.CreateDirectory(pathDir);
        Directory.CreateDirectory(hostDir);
        var envExe = Path.Combine(envDir, "ffmpeg.exe");
        var pathExe = Path.Combine(pathDir, "ffmpeg.exe");
        var hostExe = Path.Combine(hostDir, "ffmpeg.exe");
        var hostProbe = Path.Combine(hostDir, "ffprobe.exe");
        var envProbe = Path.Combine(envDir, "ffprobe.exe");
        var pluginExe = Path.Combine(Path.GetDirectoryName(scorer.Assembly.Location)!, "ffmpeg.exe");
        var createdPluginExe = !File.Exists(pluginExe);
        File.WriteAllText(envExe, "test");
        File.WriteAllText(pathExe, "test");
        File.WriteAllText(hostExe, "test");
        File.WriteAllText(hostProbe, "test");
        File.WriteAllText(envProbe, "test");
        if (createdPluginExe) File.WriteAllText(pluginExe, "test");

        var hostAssembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("VmafxBridge.SmokeHost"), AssemblyBuilderAccess.Run);
        var hostType = hostAssembly.DefineDynamicModule("Main").DefineType("FFmpegFreeUI.设置_v6", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
        var hostMethod = hostType.DefineMethod("获取FFmpeg进程文件名", MethodAttributes.Public | MethodAttributes.Static, typeof(string), new[] { typeof(int) });
        hostMethod.DefineParameter(1, ParameterAttributes.Optional | ParameterAttributes.HasDefault, "功能").SetConstant(0);
        var il = hostMethod.GetILGenerator();
        il.Emit(OpCodes.Ldstr, hostExe);
        il.Emit(OpCodes.Ret);
        var probeMethod = hostType.DefineMethod("获取FFprobe进程文件名", MethodAttributes.Public | MethodAttributes.Static, typeof(string), new[] { typeof(int) });
        probeMethod.DefineParameter(1, ParameterAttributes.Optional | ParameterAttributes.HasDefault, "功能").SetConstant(0);
        var probeIl = probeMethod.GetILGenerator();
        probeIl.Emit(OpCodes.Ldstr, hostProbe);
        probeIl.Emit(OpCodes.Ret);
        hostType.CreateType();

        var legacyAssembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("VmafxBridge.LegacyHost"), AssemblyBuilderAccess.Run);
        var legacyType = legacyAssembly.DefineDynamicModule("Main").DefineType("VmafxBridge.LegacyHostApi", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
        var legacyMethod = legacyType.DefineMethod("GetExecutable", MethodAttributes.Public | MethodAttributes.Static, typeof(string), Type.EmptyTypes);
        var legacyIl = legacyMethod.GetILGenerator();
        legacyIl.Emit(OpCodes.Ldstr, hostExe);
        legacyIl.Emit(OpCodes.Ret);
        legacyType.CreateType();
        var invokeHostMethod = scorer.GetMethod("InvokeHostMethod", StaticMembers)!;
        Require(string.Equals((string)invokeHostMethod.Invoke(null, new object[] { legacyMethod })!, hostExe, StringComparison.Ordinal), "Legacy zero-argument host APIs should remain supported");

        var previousOverride = Environment.GetEnvironmentVariable("VMAFX_FFMPEG");
        var previousProbeOverride = Environment.GetEnvironmentVariable("VMAFX_FFPROBE");
        var previousPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            var find = scorer.GetMethod("FindFfmpeg", StaticMembers)!;
            Environment.SetEnvironmentVariable("VMAFX_FFMPEG", envExe);
            Environment.SetEnvironmentVariable("VMAFX_FFPROBE", null);
            Environment.SetEnvironmentVariable("PATH", pathDir);
            Require(string.Equals(Path.GetFullPath((string)find.Invoke(null, null)!), Path.GetFullPath(envExe), StringComparison.OrdinalIgnoreCase), "VMAFX_FFMPEG should win over PATH and host configuration");

            Environment.SetEnvironmentVariable("VMAFX_FFMPEG", null);
            Require(string.Equals(Path.GetFullPath((string)find.Invoke(null, null)!), Path.GetFullPath(hostExe), StringComparison.OrdinalIgnoreCase), "Host selection (including optional API arguments) should win over bundled and PATH candidates");
            var findProbe = scorer.GetMethod("FindHostFfprobe", StaticMembers)!;
            Require(string.Equals(Path.GetFullPath((string)findProbe.Invoke(null, null)!), Path.GetFullPath(hostProbe), StringComparison.OrdinalIgnoreCase), "Host ffprobe selection should support optional API arguments");
            var probeProperty = scorer.GetProperty("FfprobePath", StaticMembers)!;
            Require(string.Equals(Path.GetFullPath((string)probeProperty.GetValue(null)!), Path.GetFullPath(hostProbe), StringComparison.OrdinalIgnoreCase), "Ffprobe should follow the host-selected FFmpeg toolchain when no explicit override is set");
            Environment.SetEnvironmentVariable("VMAFX_FFPROBE", envProbe);
            Require(string.Equals(Path.GetFullPath((string)probeProperty.GetValue(null)!), Path.GetFullPath(envProbe), StringComparison.OrdinalIgnoreCase), "VMAFX_FFPROBE should override host selection");
            Environment.SetEnvironmentVariable("VMAFX_FFPROBE", null);
            Require(string.Equals(Path.GetFullPath((string)find.Invoke(null, null)!), Path.GetFullPath(hostExe), StringComparison.OrdinalIgnoreCase), "Host selection should win over PATH");

            Environment.SetEnvironmentVariable("PATH", "");
            Require(string.Equals(Path.GetFullPath((string)find.Invoke(null, null)!), Path.GetFullPath(hostExe), StringComparison.OrdinalIgnoreCase), "Host reflection should remain a fallback");
        }
        finally
        {
            Environment.SetEnvironmentVariable("VMAFX_FFMPEG", previousOverride);
            Environment.SetEnvironmentVariable("VMAFX_FFPROBE", previousProbeOverride);
            Environment.SetEnvironmentVariable("PATH", previousPath);
            if (createdPluginExe) File.Delete(pluginExe);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

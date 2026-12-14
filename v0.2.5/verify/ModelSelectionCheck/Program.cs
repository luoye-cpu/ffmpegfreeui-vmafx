using System.IO.Compression;
using System.Reflection;
using System.Security.Principal;
using VmafxBridge;

Console.WriteLine("Identity: " + WindowsIdentity.GetCurrent().Name);
Console.WriteLine("LocalAppData: " + Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

var assembly = typeof(ScorerRun).Assembly;
foreach (var resourceName in assembly.GetManifestResourceNames())
{
    Console.WriteLine("Resource: " + resourceName);
}
using (var resource = assembly.GetManifestResourceStream("VmafxBridge.Runtime.zip"))
{
    Console.WriteLine("Runtime resource: " + (resource?.Length.ToString() ?? "null"));
    if (resource is not null)
    {
        var testDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VmafxBridge",
            "extract-test-" + Guid.NewGuid().ToString("N"));
        Console.WriteLine("Test dir: " + testDir);
        try
        {
            Directory.CreateDirectory(testDir);
            using var archive = new ZipArchive(resource, ZipArchiveMode.Read);
            archive.ExtractToDirectory(testDir, true);
            Console.WriteLine("Extract test scorer: " + File.Exists(Path.Combine(testDir, "vmafx-score.exe")));
            Console.WriteLine("Extract test models: " + Directory.GetFiles(Path.Combine(testDir, "models"), "*.json", SearchOption.AllDirectories).Length);
        }
        catch (Exception ex)
        {
            Console.WriteLine("Extract failure: " + ex);
        }
    }
}

var names = new[]
{
    "vmaf_v1.0.16_3d0h", "vmaf_v1.0.16_5d0h",
    "vmaf_v1.0.16_1d5h_2160", "vmaf_v1.0.16_3d0h_2160",
    "vmaf_v1.0.16_hfr_3d0h", "vmaf_v1.0.16_hfr_5d0h",
    "vmaf_v1.0.16_hfr_1d5h_2160", "vmaf_v1.0.16_hfr_3d0h_2160",
    "hdr_vmaf_v1.1.8_3d0h", "hdr_vmaf_v1.1.8_5d0h",
    "hdr_vmaf_v1.1.8_1d5h_2160", "hdr_vmaf_v1.1.8_3d0h_2160",
    "hdr_vmaf_v1.1.8_hfr_3d0h", "hdr_vmaf_v1.1.8_hfr_5d0h",
    "hdr_vmaf_v1.1.8_hfr_1d5h_2160", "hdr_vmaf_v1.1.8_hfr_3d0h_2160"
};
var models = names.Select(name => new ModelInfo
{
    Name = name,
    Hdr = name.StartsWith("hdr_", StringComparison.Ordinal)
}).ToList();

var type = typeof(VmafxLakePanel);
var method = type.GetMethod("SelectTierVmafModel", BindingFlags.NonPublic | BindingFlags.Static);
if (method is null)
{
    Console.WriteLine("SelectTierVmafModel not found");
    return 1;
}

foreach (var is4k in new[] { false, true })
{
    foreach (var hfr in new[] { false, true })
    {
        foreach (var hdr in new[] { false, true })
        {
            var subset = models.Where(m => m.Hdr == hdr && m.Is4K == is4k).ToList();
            var selected = (ModelInfo)method.Invoke(null, new object[] { subset, is4k, hfr });
            Console.WriteLine($"{(is4k ? "4K" : "1080p"),-6} {(hfr ? "HFR" : "SDR-fps"),-8} {(hdr ? "HDR" : "SDR"),-4} -> {selected.Name}");
        }
    }
}

models.Sort(ModelInfo.CompareForDisplay);
Console.WriteLine("Display order: " + string.Join(", ", models.Select(m => m.Name)));
Console.WriteLine("AssetRoot: " + ScorerRun.AssetRoot);
Console.WriteLine("ScorerExists: " + File.Exists(ScorerRun.ScorerPath));
Console.WriteLine("ModelCount: " + ScorerRun.ListModels().Count);

var jsonPath = Path.Combine(ScorerRun.AssetRoot, "single-file-score.json");
var scoreArgs = new[]
{
    "score",
    "--ref", @"C:\PLAN\VMAF\ff_ref_h264.mp4",
    "--dist", @"C:\PLAN\VMAF\ff_dis_h264.mp4",
    "--model", Path.Combine(ScorerRun.ModelsDir, "vmaf_v1.0.16", "vmaf_v1.0.16_3d0h.json"),
    "--json", jsonPath,
    "--ffmpeg", ScorerRun.FfmpegPath,
    "--ffprobe", ScorerRun.FfprobePath,
    "--threads", "1"
};
var scoreError = "";
var scoreOutput = ScorerRun.RunCapture(scoreArgs, ref scoreError);
Console.WriteLine("ScoreContains62472: " + scoreOutput.Contains("62.47", StringComparison.Ordinal));
Console.WriteLine("ScoreError: " + scoreError);

return 0;

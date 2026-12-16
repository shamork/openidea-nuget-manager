using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
var stdout = Console.Out;
Console.SetOut(Console.Error);
var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
try
{
    // Resolve NuGet and its platform-specific dependencies from the installed SDK, never from the workspace.
    var sdkRoot = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "../../..", "sdk"));
    var sdk = Directory.EnumerateDirectories(sdkRoot, "10.*")
        .Where(d => File.Exists(Path.Combine(d, "NuGet.Protocol.dll")))
        .MaxBy(d => Version.TryParse(Path.GetFileName(d).Split('-')[0], out var v) ? v : null)
        ?? throw new InvalidOperationException("请安装 .NET 10 SDK（仅运行时不够）。");
    AssemblyLoadContext.Default.Resolving += (context, name) => {
        if (name.Name is null || Path.GetFileName(name.Name) != name.Name) return null;
        var path = Path.Combine(sdk, name.Name + ".dll");
        return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
    };
    using var doc = await JsonDocument.ParseAsync(Console.OpenStandardInput());
    var m = doc.RootElement;
    var root = m.Text("root");
    if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root)) throw new ArgumentException("请先打开项目目录。");
    var result = await Dispatch(root, m);
    stdout.Write(JsonSerializer.Serialize(result, options));
}
catch (Exception ex)
{
    stdout.Write(JsonSerializer.Serialize(new { error = Clean(ex.GetBaseException().Message) }));
}

static async Task<object> Dispatch(string root, JsonElement m)
{
    var op = m.Text("op");
    object result = op switch {
        "scan" => Projects.Scan(root, m),
        "restore" => await Projects.Restore(root, m),
        "preview" or "apply" => await Projects.Change(root, m),
        "console" => await PackageConsole.Run(root, m),
        "sources" or "sourceEdit" or "search" or "details" or "downloads" or "updates" or "folders" or "clear" or "openFolder" or "openConfig" => await Feeds.Run(root, m),
        _ => throw new ArgumentException("未知 NuGet 操作。")
    };
    if (op is "apply" or "restore" or "console") {
        var response = JsonSerializer.SerializeToElement(result, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (response.TryGetProperty("log", out var log)) return new { log = Clean(log.GetString() ?? "") };
        return response;
    }
    return result;
}

static string Clean(string text)
{
    text = Regex.Replace(text, @"(?i)\b(https?://)[^\s/]+@", "$1***@");
    text = Regex.Replace(text, @"(?i)(https?://[^\s?]+)\?\S+", "$1?***");
    return Regex.Replace(text, @"(?i)\b(password|token|apikey|authorization)\s*[:=]\s*[^\r\n]+", "$1=***");
}

static class MessageFields
{
    public static string Text(this JsonElement m, string key) =>
        m.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
    public static bool Flag(this JsonElement m, string key) =>
        m.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
}

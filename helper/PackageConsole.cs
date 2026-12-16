using System.Text.Json;
using System.Text.RegularExpressions;
using NuGet.Versioning;

// NuGet command syntax only. No shell, script evaluation or direct writes from console input.
static class PackageConsole
{
    const string Help = "Get-Package [名称] [-Updates] [-ProjectName 项目]\nFind-Package 关键词 [-Source 源] [-Prerelease]\nInstall-Package / Update-Package / Uninstall-Package 包名 [-Version 版本] [-ProjectName 项目] [-Source 源]\nUpdate-Package [名称通配符，如 Microsoft.*] 可批量更新。多项目安装请指定项目。写入前先预览。仅支持上述 NuGet 命令，不执行 PowerShell 脚本。";
    static JsonElement Json(object obj) => JsonSerializer.SerializeToElement(obj, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    public static async Task<object> Run(string root, JsonElement m)
    {
        var line = m.Text("line").Trim();
        if (line.Length > 2048 || line.IndexOfAny([';', '|', '`', '$', '\n', '\r', '&', '<', '>']) >= 0) throw new ArgumentException("不支持脚本或复合命令。");
        var tokens = Regex.Matches(line, "\"[^\"]*\"|'[^']*'|[^\\s\"']+").Select(x => x.Value.Trim('\'', '"')).ToArray();
        var cmd = tokens.FirstOrDefault()?.ToLowerInvariant();
        if (cmd is null or "help" or "get-help" or "?") return new { log = Help };
        if (cmd is not ("get-package" or "find-package" or "install-package" or "uninstall-package" or "update-package")) throw new ArgumentException(Help);
        string id = "", project = "", source = m.Text("source"), version = "";
        JsonElement? sourceNames = m.TryGetProperty("sourceNames", out var names) ? names : null;
        var prerelease = m.Flag("prerelease");
        JsonElement? settings = m.TryGetProperty("settings", out var prefs) ? prefs : null;
        bool updates = false;
        for (int i = 1; i < tokens.Length; i++) {
            var arg = tokens[i];
            string Next() => ++i < tokens.Length && !tokens[i].StartsWith('-') ? tokens[i] : throw new ArgumentException($"{arg} 缺少参数");
            switch (arg.ToLowerInvariant()) {
                case "-id": case "-name": id = Next(); break;
                case "-version": version = Next(); break;
                case "-projectname": project = Next(); break;
                case "-source":
                    source = Next();
                    if (source.Length == 0) throw new ArgumentException("请指定包源名称。");
                    sourceNames = null;
                    break;
                case "-updates" when cmd == "get-package": updates = true; break;
                case "-prerelease": case "-includeprerelease": prerelease = true; break;
                default:
                    if (arg.StartsWith('-') || id.Length > 0) throw new ArgumentException($"不支持的参数：{arg}");
                    id = arg; break;
            }
        }
        if (cmd == "find-package") {
            var result = Json(await Feeds.Run(root, Json(new { op = "search", scope = m.Text("scope"), query = id, source, sourceNames, prerelease, settings, skip = 0 })));
            var rows = result.GetProperty("packages").EnumerateArray().Select(p => $"{p.Text("id")}  {p.Text("version")}  {p.Text("source")}");
            return new { log = string.Join('\n', rows.Concat(result.GetProperty("warnings").EnumerateArray().Select(w => w.GetString())).DefaultIfEmpty("没有找到匹配包")) };
        }
        var scan = Json(Projects.Scan(root, m));
        var projects = scan.GetProperty("projects").EnumerateArray().ToArray();
        bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        var scope = m.Text("scope");
        if (project.Length > 0) {
            projects = projects.Where(p => Eq(p.Text("path"), project) || Eq(Path.GetFileNameWithoutExtension(p.Text("path")), project)).ToArray();
            if (projects.Length != 1) throw new ArgumentException("项目名不唯一或不存在，请使用相对路径。");
        } else if (scope.Length > 0) {
            var members = scan.GetProperty("members").TryGetProperty(scope, out var paths) ? paths.EnumerateArray().Select(x => x.GetString()).ToHashSet() : [scope];
            projects = projects.Where(p => members.Contains(p.Text("path"))).ToArray();
        }
        if (projects.Length == 0) throw new ArgumentException("当前范围没有项目。");
        var refs = projects.SelectMany(p => p.GetProperty("packages").EnumerateArray().Where(r => !r.Flag("implicit")).Select(r => (path:p.Text("path"), pkg:r))).ToArray();
        bool pattern = id.Contains('*') || id.Contains('?');
        bool Matches(string name) => pattern
            ? System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(id, name, true)
            : cmd == "get-package" ? name.Contains(id, StringComparison.OrdinalIgnoreCase) : id == "" || Eq(id, name);
        if (updates || (cmd == "update-package" && (id == "" || pattern))) {
            if (version.Length != 0) throw new ArgumentException("指定版本时请提供确切的包名。");
            var selected = refs.Where(x => Matches(x.pkg.Text("id"))).ToArray();
            var ids = selected.Select(x => x.pkg.Text("id")).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (ids.Length == 0) return new { log = "没有匹配的直接引用。" };
            var data = Json(await Feeds.Run(root, Json(new { op = "updates", scope, ids, source, sourceNames, prerelease })));
            var warnings = string.Join('\n', data.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()));
            var latest = data.GetProperty("packages").EnumerateArray().ToDictionary(p => p.Text("id"), StringComparer.OrdinalIgnoreCase);
            var batch = new List<object>();
            var rows = new List<string>();
            foreach (var (path, pkg) in selected) {
                var name = pkg.Text("id");
                if (!latest.TryGetValue(name, out var target) || !NuGetVersion.TryParse(pkg.Text("version"), out var current) ||
                    !NuGetVersion.TryParse(target.Text("version"), out var next) || current >= next) continue;
                rows.Add($"{path}  {name}  {current} → {next}");
                batch.Add(new { project = path, id = name, version = target.Text("version"), action = "add", source = target.Text("source") });
            }
            if (warnings.Length > 0) rows.Add(warnings);
            if (updates || batch.Count == 0 || warnings.Length > 0)
                return new { log = string.Join('\n', rows.DefaultIfEmpty("没有可用更新。")) };
            return new { changes = batch };
        }
        if (cmd == "get-package") {
            var rows = refs.Where(x => Matches(x.pkg.Text("id"))).Select(x => $"{x.path}  {x.pkg.Text("id")}  {x.pkg.Text("version")}");
            return new { log = string.Join('\n', rows.DefaultIfEmpty("无匹配包")) };
        }
        if (id.Length == 0) throw new ArgumentException("请指定包名。");
        if (cmd != "update-package" && projects.Length != 1) throw new ArgumentException("请指定 -ProjectName。");
        var remove = cmd == "uninstall-package";
        bool explicitVersion = version.Length > 0;
        if (!remove && (!explicitVersion || sourceNames != null)) {
            var detail = Json(await Feeds.Run(root, Json(new { op = "details", scope, id, version, source, sourceNames, prerelease, settings })));
            version = detail.Text("version");
            source = detail.Text("source");
        }
        bool NeedsChange(JsonElement pkg) => Eq(pkg.Text("id"), id) &&
            (remove || explicitVersion || !NuGetVersion.TryParse(pkg.Text("version"), out var current) || NuGetVersion.Parse(version) > current);
        var targets = projects.Where(p => cmd == "install-package" || refs.Any(x => x.path == p.Text("path") && NeedsChange(x.pkg)));
        var changes = targets.Select(p => new { project = p.Text("path"), id, version, action = remove ? "remove" : "add", source }).ToArray();
        if (changes.Length == 0) throw new ArgumentException("没有可更改的直接引用。");
        return new { changes };
    }
}

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Packaging;
using NuGet.ProjectModel;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;

static class Projects
{
    static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    static readonly StringComparer Paths = OperatingSystem.IsWindows() ? Ids : StringComparer.Ordinal;
    static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
    static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    // Requests can select only paths from discovery, never supply a path to the filesystem or CLI.
    static IEnumerable<string> Discover(DirectoryInfo dir)
    {
        foreach (var entry in dir.EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (entry is DirectoryInfo child)
            {
                if (child.Name.ToLowerInvariant() is ".git" or ".vs" or ".idea" or "node_modules" or "obj" or "bin" or ".nuget") continue;
                foreach (var path in Discover(child)) yield return path;
            }
            else if (entry.Extension.ToLowerInvariant() is ".csproj" or ".fsproj" or ".vbproj" or ".sln" or ".slnx")
                yield return entry.FullName;
        }
    }

    static bool Exists(string root, string path)
    {
        var current = root;
        foreach (var part in Relative(root, path).Split('/'))
        {
            if (part == ".." || Path.IsPathRooted(part)) throw new IOException("Path outside workspace.");
            current = Path.Combine(current, part);
            if (!Path.Exists(current)) return false;
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Linked paths are unsupported: {current}");
        }
        return true;
    }

    static XDocument Load(byte[] data)
    {
        using var input = new MemoryStream(data, writable: false);
        using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
    }

    sealed class XmlFile(string path)
    {
        public readonly string Path = path;
        public readonly byte[] Original = File.ReadAllBytes(path);
        XDocument? document;
        public XElement Root => (document ??= Load(Original)).Root!;
        public IEnumerable<XElement> Items(string kind) => Root.Descendants(Root.Name.Namespace + kind);
        public IEnumerable<XElement> Matches(string kind, string id) => Items(kind).Where(x =>
            Ids.Equals(Include(x), id) || Ids.Equals((string?)x.Attribute("Update"), id) || Ids.Equals((string?)x.Attribute("Remove"), id));

        public XElement Add(string kind, string id)
        {
            var ns = Root.Name.Namespace;
            var group = Root.Elements(ns + "ItemGroup").LastOrDefault(g => !g.HasAttributes && g.Elements(ns + kind).Any());
            if (group == null)
            {
                group = new XElement(ns + "ItemGroup", "\n  ");
                if (Root.LastNode is XText end && string.IsNullOrWhiteSpace(end.Value)) end.AddBeforeSelf("\n  ", group);
                else Root.Add("\n  ", group, "\n");
            }
            var item = new XElement(ns + kind, new XAttribute("Include", id));
            if (group.LastNode is XText space && string.IsNullOrWhiteSpace(space.Value)) space.AddBeforeSelf("\n    ", item);
            else group.Add("\n    ", item, "\n  ");
            return item;
        }

        public byte[] Serialize()
        {
            if (Root.Name.LocalName != "Project" || Original.AsSpan(0, Math.Min(4, Original.Length)).Contains((byte)0) ||
                (document!.Declaration?.Encoding is string encoding && !Ids.Equals(encoding, "utf-8")))
                throw new InvalidOperationException($"仅支持修改 UTF-8 编码的 MSBuild 项目：{Path}");
            using var stream = new MemoryStream();
            using (var writer = XmlWriter.Create(stream, new XmlWriterSettings {
                Encoding = new UTF8Encoding(Original.AsSpan().StartsWith(Encoding.UTF8.Preamble)),
                OmitXmlDeclaration = document.Declaration == null,
                NewLineChars = Original.AsSpan().IndexOf("\r\n"u8) >= 0 ? "\r\n" : "\n"
            })) document.Save(writer);
            return stream.ToArray();
        }
    }

    static string Meta(XElement? item, string name) => item == null ? "" :
        ((string?)item.Attribute(name) ?? item.Element(item.Name.Namespace + name)?.Value ?? "").Trim();
    static string Include(XElement item) => (string?)item.Attribute("Include") ?? "";
    static bool Conditional(XElement item) => item.AncestorsAndSelf().Any(x => x.Attribute("Condition") != null || x.Name.LocalName == "Choose");

    sealed record Project(string Path, XmlFile File, XmlFile? Central, XmlFile? Legacy)
    {
        public IEnumerable<XElement> References => File.Items("PackageReference").Where(x => Include(x) != "");
        public string Version(XElement item) => Meta(item, "VersionOverride") is { Length: > 0 } value ? value :
            Meta(item, "Version") is { Length: > 0 } local ? local : Meta(Central?.Matches("PackageVersion", Include(item)).FirstOrDefault(), "Version");
        public LockFile? Assets(string root)
        {
            var path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(File.Path)!, "obj", "project.assets.json");
            return Exists(root, path) ? new LockFileFormat().Read(path) : null;
        }
    }

    sealed class Workspace(string root)
    {
        public readonly Dictionary<string, string> Files = Discover(new DirectoryInfo(root)).Order(StringComparer.Ordinal)
            .ToDictionary(path => Relative(root, path), Paths);
        public IEnumerable<string> Solutions => Files.Keys.Where(path => !path.EndsWith("proj", StringComparison.OrdinalIgnoreCase));
        public IEnumerable<string> ProjectPaths => Files.Keys.Where(path => path.EndsWith("proj", StringComparison.OrdinalIgnoreCase));
        readonly Dictionary<string, XmlFile> xml = new(Paths);

        XmlFile Read(string file) => xml.TryGetValue(file, out var doc) ? doc : xml[file] = new XmlFile(file);

        public Project Open(string path)
        {
            var file = Read(Files[path]);
            var dir = Path.GetDirectoryName(file.Path)!;
            var config = Path.Combine(dir, "packages.config");
            XmlFile? central = null;
            for (var parent = dir; ; parent = Path.GetDirectoryName(parent)!)
            {
                var props = Path.Combine(parent, "Directory.Packages.props");
                if (Exists(root, props)) { central = Read(props); break; }
                if (Relative(root, parent) == ".") break;
            }
            var setting = file.Items("ManagePackageVersionsCentrally").LastOrDefault() ?? central?.Items("ManagePackageVersionsCentrally").LastOrDefault();
            if (Ids.Equals(setting?.Value.Trim(), "false") && !Conditional(setting!)) central = null;
            // SDK migrations can intentionally leave packages.config beside the converted project.
            var sdkStyle = file.Root.Attribute("Sdk") != null || file.Items("Sdk").Any() || file.Items("Import").Any(x => x.Attribute("Sdk") != null);
            return new Project(path, file, central, !sdkStyle && Exists(root, config) ? Read(config) : null);
        }

        public string[] Members(string solution)
        {
            var path = Files[solution];
            var names = path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
                ? Read(path).Items("Project").Select(x => (string?)x.Attribute("Path") ?? "")
                : File.ReadLines(path).Select(line => Regex.Match(line, "^\\s*Project\\(\"[^\"]+\"\\)\\s*=\\s*\"[^\"]*\"\\s*,\\s*\"([^\"]+)\"").Groups[1].Value);
            return names.Where(x => x.Length != 0).Select(x => Relative(root, Path.GetFullPath(x.Replace('\\', '/'), Path.GetDirectoryName(path)!)))
                .Where(x => x.EndsWith("proj", StringComparison.OrdinalIgnoreCase) && Files.ContainsKey(x)).Distinct(Paths).ToArray();
        }
    }

    sealed class PackageCache
    {
        readonly string? global;
        readonly Dictionary<string, string> feeds = new(Paths);
        readonly Dictionary<string, string> sources = new(Paths);
        readonly HashSet<string> icons = new(Ids);
        int remaining = 2 * 1024 * 1024; // Encoded characters, shared by every project in this scan.

        public PackageCache(string configDir)
        {
            try
            {
                var user = Settings.LoadDefaultSettings(null, null, new XPlatMachineWideSetting());
                global = LocalFolder(SettingsUtility.GetGlobalPackagesFolder(user));
                var settings = Settings.LoadDefaultSettings(configDir, null, new XPlatMachineWideSetting());
                foreach (var feed in new PackageSourceProvider(settings).LoadPackageSources())
                    if (!Uri.TryCreate(feed.Name, UriKind.Absolute, out _)) feeds.TryAdd(feed.Source, feed.Name);
            }
            catch (Exception e) when (e is NuGetConfigurationException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Broken settings must not prevent reading project references.
            }
        }

        static string? LocalFolder(string path)
        {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.StartsWith("//")) return null;
            path = Path.GetFullPath(path);
            return Exists(Path.GetPathRoot(path)!, path) ? path : null;
        }

        public string? Folder(string root, LockFile? assets)
        {
            // Assets are workspace input, not permission to read an arbitrary external cache.
            if (assets?.PackageFolders.FirstOrDefault()?.Path is { } path && Path.IsPathFullyQualified(path))
            {
                try
                {
                    path = Path.GetFullPath(path);
                    if (PathUtility.IsChildOfDirectory(root, path)) return LocalFolder(path) ?? global;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
            }
            return global;
        }

        static byte[]? Read(string dir, string name, int limit)
        {
            var path = Path.Combine(dir, name);
            if (!Exists(dir, path) || !File.Exists(path)) return null;
            using var file = File.OpenRead(path);
            var length = file.Length;
            if (length <= 0 || length > limit) return null;
            var data = new byte[(int)length];
            file.ReadExactly(data);
            return data;
        }

        string Source(string dir)
        {
            try
            {
                if (Read(dir, ".nupkg.metadata", 16 * 1024) is { } data)
                {
                    using var doc = JsonDocument.Parse(data);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                        return feeds.GetValueOrDefault(doc.RootElement.Text("source"), "");
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
            return "";
        }

        string Icon(string dir, string id)
        {
            if (remaining <= 32 || icons.Contains(id)) return "";
            var name = "icon.png";
            if (Read(dir, id + ".nuspec", 256 * 1024) is { } spec && Load(spec).Root is { } package &&
                Meta(package.Element(package.Name.Namespace + "metadata"), "icon") is { Length: > 0 } icon)
                name = icon.Replace('\\', '/');
            if (name.Length > 512 || name.Contains(':') || name.Split('/').Any(p => p is "" or "." or ".." || p.EndsWith(' ') || p.EndsWith('.')))
                return "";
            var ext = Path.GetExtension(name).ToLowerInvariant();
            if (ext is not (".png" or ".jpg" or ".jpeg") ||
                Read(dir, name, Math.Min(128 * 1024, (remaining - 32) / 4 * 3)) is not { } bytes) return "";
            var png = ext == ".png";
            if (png ? bytes is not [137, 80, 78, 71, 13, 10, 26, 10, ..] : bytes is not [255, 216, 255, ..]) return "";
            var url = (png ? "data:image/png;base64," : "data:image/jpeg;base64,") + Convert.ToBase64String(bytes);
            remaining -= url.Length;
            icons.Add(id);
            return url;
        }

        public (string Icon, string Source) Get(string? folder, string id, string version)
        {
            if (folder == null || id.Length is 0 or > 100 || !PackageIdValidator.IsValidPackageId(id) ||
                !NuGetVersion.TryParse(version, out var parsed)) return ("", "");
            id = id.ToLowerInvariant();
            var dir = Path.Combine(folder, id, parsed.ToNormalizedString().ToLowerInvariant());
            if (sources.TryGetValue(dir, out var source)) return ("", source);
            source = "";
            try
            {
                if (Exists(folder, dir))
                {
                    sources[dir] = source = Source(dir);
                    return (Icon(dir, id), source);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or XmlException) { }
            sources[dir] = source;
            return ("", source);
        }
    }

    static object Packages(string root, Project project, PackageCache? cache)
    {
        var packages = new List<object>();
        var direct = new HashSet<string>(Ids);
        var resolved = new Dictionary<string, string>(Ids);
        var parents = new Dictionary<string, SortedSet<string>>(Ids);
        var assets = project.Assets(root);
        var folder = cache?.Folder(root, assets);
        if (assets != null)
        {
            foreach (var lib in assets.Targets.SelectMany(target => target.Libraries))
            {
                if (lib.Name == null) continue;
                if (lib.Type == "package") resolved.TryAdd(lib.Name, lib.Version!.ToNormalizedString());
                foreach (var dependency in lib.Dependencies)
                {
                    if (!parents.TryGetValue(dependency.Id, out var list)) parents[dependency.Id] = list = new(Ids);
                    list.Add(lib.Name);
                }
            }
        }
        void Add(string id, string version, string central, bool indirect)
        {
            if (!indirect) direct.Add(id);
            var actual = resolved.GetValueOrDefault(id, version);
            if (version == "" || version.Contains("$(")) version = actual;
            var (icon, source) = cache?.Get(folder, id, actual) ?? ("", "");
            packages.Add(new { id, version, @implicit = indirect, parents = parents.GetValueOrDefault(id)?.ToArray() ?? [], central, icon, source });
        }
        foreach (var item in project.References)
            Add(Include(item), project.Version(item), project.Central != null && Meta(item, "VersionOverride") == "" && Meta(item, "Version") == ""
                ? Relative(root, project.Central.Path) : "", false);
        if (project.Legacy != null)
            foreach (var entry in project.Legacy.Items("package"))
                if (entry.Attribute("id") is { } id) Add(id.Value, (string?)entry.Attribute("version") ?? "", "", false);
        foreach (var (id, version) in resolved)
            if (!direct.Contains(id)) Add(id, version, "", true);
        return packages;
    }

    public static object Scan(string root, JsonElement m)
    {
        var workspace = new Workspace(root);
        var solutions = workspace.Solutions.ToArray();
        var configDir = workspace.Files.TryGetValue(m.Text("scope"), out var target) ? Path.GetDirectoryName(target)! : root;
        var cache = m.Text("op") == "scan" ? new PackageCache(configDir) : null;
        return new {
            projects = workspace.ProjectPaths.Select(path => new { path, packages = Packages(root, workspace.Open(path), cache) }).ToArray(),
            solutions, members = solutions.ToDictionary(path => path, workspace.Members)
        };
    }

    static FileStream Exclusive(string root) => new(Path.Combine(root, ".openidea.nuget.lock"), FileMode.CreateNew,
        FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);

    static async Task<string> RunRestore(string root, IEnumerable<Project> projects, bool force, CancellationToken cancellation)
    {
        var log = new StringBuilder();
        foreach (var project in projects)
        {
            cancellation.ThrowIfCancellationRequested();
            if (project.Legacy != null) throw new InvalidOperationException($"{project.Path} 使用 packages.config，请通过 MSBuild 或 NuGet.exe 还原。");
            if (!Exists(root, project.File.Path)) throw new IOException($"项目不存在：{project.Path}");
            Exists(root, Path.Combine(Path.GetDirectoryName(project.File.Path)!, "obj"));
            var start = new ProcessStartInfo(Environment.ProcessPath!) {
                WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                CreateNoWindow = true, ArgumentList = { "restore", project.File.Path, "--verbosity", "minimal" }
            };
            if (force) start.ArgumentList.Add("--force");
            using var process = Process.Start(start) ?? throw new IOException("Could not start dotnet restore.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync(cancellation); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw new TimeoutException($"Restore timed out: {project.Path}");
            }
            log.AppendLine(project.Path).Append(await output).Append(await error);
            if (process.ExitCode != 0) throw new InvalidOperationException($"dotnet restore failed ({process.ExitCode}):\n{log}");
        }
        return log.ToString();
    }

    public static async Task<object> Restore(string root, JsonElement m)
    {
        using var guard = Exclusive(root);
        var workspace = new Workspace(root);
        var scope = m.Text("scope");
        string[] paths = scope == "" ? workspace.ProjectPaths.ToArray() : workspace.Solutions.Contains(scope, Paths)
            ? workspace.Members(scope) : workspace.ProjectPaths.Contains(scope, Paths) ? [scope] : [];
        if (paths.Length == 0) throw new InvalidOperationException("请选择工作区内的 .NET 项目或解决方案。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        return new { log = await RunRestore(root, paths.Select(workspace.Open), m.Flag("force"), timeout.Token) };
    }

    static XElement? Editable(XmlFile file, string kind, string id)
    {
        var matches = file.Matches(kind, id).ToArray();
        if (matches.Length == 0) return null;
        var item = matches[0];
        if (matches.Length > 1 || Include(item) == "" || Conditional(item) || item.Parent?.Parent != file.Root ||
            item.Parent.Name.LocalName != "ItemGroup" || item.Elements().Any(Conditional))
            throw new InvalidOperationException($"重复、带条件或动态的 {kind} 请手动修改：{id}（{file.Path}）");
        return item;
    }

    static void SetVersion(XElement item, string key, string version)
    {
        var nodes = item.Elements(item.Name.Namespace + key).ToArray();
        if (nodes.Length + item.Attributes(key).Count() > 1 || nodes.Any(n => n.HasElements) ||
            (Meta(item, key) is { Length: > 0 } current && !NuGetVersion.TryParse(current, out _)))
            throw new InvalidOperationException($"{Include(item)} 的 {key} 不是单个固定版本，请手动修改。");
        if (nodes.Length > 0) nodes[0].Value = version;
        else item.SetAttributeValue(key, version);
    }

    sealed record ChangeRequest(string Project, string Id, string Version, string Action, string Source);

    // Restore still resolves dependencies through NuGet.Config and source mapping. A cache hit
    // is safe for a selected feed only if it has exactly the selected package's content.
    static async Task<string> PackageHash(PackageSource source, ChangeRequest change, CancellationToken token)
    {
        var resource = await Repository.Factory.GetCoreV3(source).GetResourceAsync<FindPackageByIdResource>(token);
        using var context = new SourceCacheContext { NoCache = true, DirectDownload = true };
        // NuGet seeks on the destination stream. Keep large packages out of memory.
        await using var stream = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        if (!await resource.CopyNupkgToStreamAsync(change.Id, NuGetVersion.Parse(change.Version), stream, context, NullLogger.Instance, token))
            throw new InvalidOperationException($"源 {source.Name} 中找不到 {change.Id} {change.Version}。");
        stream.Position = 0;
        return Convert.ToBase64String(await SHA512.HashDataAsync(stream, token));
    }

    static void Replace(string root, string path, byte[] expected, byte[] data)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (!Exists(root, path) || File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly)) throw new IOException($"Cannot edit {path}");
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write)) stream.Write(data);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, File.GetUnixFileMode(path));
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(expected)) throw new IOException($"File changed: {path}");
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    public static async Task<object> Change(string root, JsonElement m)
    {
        var apply = m.Text("op") == "apply";
        using var guard = apply ? Exclusive(root) : null;
        var workspace = new Workspace(root);
        var projects = workspace.ProjectPaths.Select(workspace.Open).ToDictionary(p => p.Path, Paths);
        var changes = m.GetProperty("changes").EnumerateArray().Select(c => new ChangeRequest(
            c.Text("project"), c.Text("id"), c.Text("version"), c.Text("action"), c.Text("source"))).ToArray();
        if (changes.Length == 0) throw new InvalidOperationException("没有选中的更改。");
        var scope = m.Text("scope");
        var configDir = workspace.Files.TryGetValue(scope, out var target) ? Path.GetDirectoryName(target)! : root;
        var settings = Settings.LoadDefaultSettings(configDir, null, new XPlatMachineWideSetting());
        var mapping = PackageSourceMapping.GetPackageSourceMapping(settings);
        var sources = new PackageSourceProvider(settings).LoadPackageSources()
            .Where(s => s.IsEnabled).ToDictionary(s => s.Name, Ids);
        var summary = new StringBuilder();
        var dirty = new HashSet<XmlFile>();
        var affected = new HashSet<Project>();
        var central = new Dictionary<XmlFile, Dictionary<string, ChangeRequest>>();
        var requested = new Dictionary<Project, HashSet<string>>();
        var checks = new Dictionary<Project, List<ChangeRequest>>();
        void Check(Project project, ChangeRequest change)
        {
            affected.Add(project);
            if (!checks.TryGetValue(project, out var list)) checks[project] = list = [];
            list.Add(change);
        }
        foreach (var change in changes)
        {
            var (path, id, version, action, source) = change;
            if (!projects.TryGetValue(path, out var project) || !PackageIdValidator.IsValidPackageId(id) || id.Length > 100 || action is not ("remove" or "add"))
                throw new ArgumentException("项目、包 ID 或操作无效。");
            if (project.Legacy != null) throw new InvalidOperationException($"{path} 使用 packages.config，仅支持查看，请先迁移至 PackageReference。");
            if (!requested.TryGetValue(project, out var ids)) requested[project] = ids = new(Ids);
            if (!ids.Add(id)) throw new ArgumentException($"重复操作：{path} 中的 {id}");
            var reference = Editable(project.File, "PackageReference", id);
            var old = reference == null ? "" : project.Version(reference);
            affected.Add(project);
            if (action == "remove")
            {
                if (reference == null) throw new InvalidOperationException($"{path} 未直接引用 {id}。");
                summary.AppendLine($"{path}：卸载 {id} {old}" + (project.Central == null ? "" : "（保留共享 PackageVersion）"));
                if (reference.PreviousNode is XText indent && string.IsNullOrWhiteSpace(indent.Value)) indent.Remove();
                reference.Remove();
                dirty.Add(project.File);
                continue;
            }
            if (source != "" && mapping.IsEnabled && !mapping.GetConfiguredPackageSources(id).Contains(source, Ids))
                throw new ArgumentException($"包源映射不允许从 {source} 安装 {id}。");
            if (!NuGetVersion.TryParse(version, out _) || (source != "" && !sources.ContainsKey(source)))
                throw new ArgumentException($"请为 {id} 指定确切的 NuGet 版本和可用的包源。");
            summary.AppendLine($"{path}：{id} {(reference == null ? "安装" : old + " →")} {version}" + (source == "" ? "" : $" [{source}]"));
            if (reference == null)
            {
                reference = project.File.Add("PackageReference", id);
                dirty.Add(project.File);
            }
            var localOverride = Meta(reference, "VersionOverride") != "";
            if (project.Central == null || localOverride)
            {
                SetVersion(reference, localOverride ? "VersionOverride" : "Version", version);
                dirty.Add(project.File);
                Check(project, change);
                continue;
            }
            if (Meta(reference, "Version") != "" || project.Central.Items("Import").Any() ||
                project.File.Items("ManagePackageVersionsCentrally").Concat(project.Central.Items("ManagePackageVersionsCentrally"))
                    .Any(x => Conditional(x) || !bool.TryParse(x.Value, out _)))
                throw new InvalidOperationException($"导入、条件或混合的集中版本配置请手动修改：{path}");
            if (!central.TryGetValue(project.Central, out var versions)) central[project.Central] = versions = new(Ids);
            if (versions.TryGetValue(id, out var previous) && (previous.Version != version || !Ids.Equals(previous.Source, source)))
                throw new ArgumentException($"{id} 的集中版本或包源存在冲突。");
            versions[id] = change;
        }
        foreach (var (file, versions) in central)
        {
            foreach (var (id, change) in versions)
            {
                var item = Editable(file, "PackageVersion", id);
                var before = Meta(item, "Version");
                var changed = before != change.Version;
                if (changed)
                {
                    SetVersion(item ?? file.Add("PackageVersion", id), "Version", change.Version);
                    dirty.Add(file);
                    summary.AppendLine($"{Relative(root, file.Path)}: {id} {before} → {change.Version}");
                }
                foreach (var project in projects.Values.Where(p => p.Central == file))
                {
                    if (!changed && !affected.Contains(project)) continue;
                    var uses = project.References.Any(x => Ids.Equals(Include(x), id) && Meta(x, "VersionOverride") == "");
                    if (uses) Check(project, change);
                    if (changed && (uses || file.Items("CentralPackageTransitivePinningEnabled").Concat(project.File.Items("CentralPackageTransitivePinningEnabled")).Any(x => !Ids.Equals(x.Value.Trim(), "false"))))
                    {
                        affected.Add(project);
                        summary.AppendLine($"  {project.Path}（{(uses ? "共享版本" : "可能锁定传递依赖")}）");
                    }
                }
            }
        }
        summary.AppendLine("按 NuGet.Config 的包源和映射还原。指定包源时核对包的 SHA-512，允许使用内容相同的缓存。");
        var targets = affected.OrderBy(p => p.Path, StringComparer.Ordinal).ToArray();
        var edits = dirty.ToDictionary(file => file, file => file.Serialize());
        var inputs = targets.SelectMany(p => new[] { p.File, p.Central }).OfType<XmlFile>().Distinct().OrderBy(f => f.Path, StringComparer.Ordinal)
            .Select(f => new { f.Path, original = Hash(f.Original), updated = edits.TryGetValue(f, out var bytes) ? Hash(bytes) : "" });
        var text = summary.ToString();
        var token = Hash(JsonSerializer.SerializeToUtf8Bytes(new { root, changes, text, inputs, feeds = sources.Values.Select(s => new { s.Name, s.Source }) }));
        if (!apply) return new { summary = text, token };
        if (token != m.Text("token")) throw new InvalidOperationException("项目或请求已变化，请重新预览。");

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        NuGet.Credentials.DefaultCredentialServiceUtility.SetupDefaultCredentialService(NullLogger.Instance, nonInteractive: true);
        var hashes = new Dictionary<(string, string, string), string>();
        foreach (var change in changes.Where(c => c.Action == "add" && c.Source != "").DistinctBy(c => (c.Id, c.Version, c.Source)))
            hashes[(change.Id, change.Version, change.Source)] = await PackageHash(sources[change.Source], change, timeout.Token);
        foreach (var file in targets.SelectMany(p => new[] { p.File, p.Central }).OfType<XmlFile>().Distinct())
            if (!dirty.Contains(file) && (!Exists(root, file.Path) || !file.Original.AsSpan().SequenceEqual(File.ReadAllBytes(file.Path))))
                throw new IOException($"文件已变化，请重新预览：{file.Path}");
        var locks = targets.Select(p => Path.Combine(Path.GetDirectoryName(p.File.Path)!, "packages.lock.json"))
            .Distinct(Paths).Where(path => Exists(root, path)).ToDictionary(path => path, File.ReadAllBytes, Paths);
        var written = new Stack<XmlFile>();
        bool restoring = false;
        try
        {
            foreach (var (file, updated) in edits)
            {
                Replace(root, file.Path, file.Original, updated);
                written.Push(file);
            }
            restoring = true;
            var log = await RunRestore(root, targets, true, timeout.Token);
            foreach (var (project, expected) in checks)
            {
                var assets = project.Assets(root) ?? throw new InvalidOperationException($"No obj/project.assets.json for {project.Path}.");
                foreach (var change in expected)
                {
                    var package = assets.Libraries.FirstOrDefault(lib => lib.Type == "package" && Ids.Equals(lib.Name, change.Id));
                    if (package == null || !NuGetVersion.Parse(change.Version).Equals(package.Version) ||
                        (change.Source != "" && hashes[(change.Id, change.Version, change.Source)] != package.Sha512))
                        throw new InvalidOperationException($"{project.Path}：还原的 {change.Id} 与版本 {change.Version} 或包源 {change.Source} 的内容不匹配。");
                }
            }
            return new { log = text + log };
        }
        catch (Exception error)
        {
            var failures = new List<string>();
            foreach (var file in written)
            {
                try { Replace(root, file.Path, edits[file], file.Original); }
                catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException) { failures.Add(rollback.Message); }
            }
            if (restoring)
            {
                foreach (var (path, original) in locks)
                {
                    try
                    {
                        if (!Exists(root, path)) throw new IOException($"锁文件已被移除：{path}");
                        var current = File.ReadAllBytes(path);
                        if (!current.AsSpan().SequenceEqual(original)) Replace(root, path, current, original);
                    }
                    catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException) { failures.Add(rollback.Message); }
                }
            }
            var status = failures.Count == 0 ? "已回滚项目修改。" : "回滚不完整：" + string.Join("；", failures);
            throw new InvalidOperationException($"{status} 请重新还原以刷新生成文件。{error.Message}");
        }
    }
}

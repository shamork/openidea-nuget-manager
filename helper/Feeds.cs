using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Credentials;
using NuGet.Frameworks;
using NuGet.Packaging;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;

static class Feeds
{
    static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    static readonly StringComparer Paths = PathUtility.GetStringComparerBasedOnOS();
    static readonly ILogger Log = NullLogger.Instance;

    public static async Task<object> Run(string root, JsonElement m)
    {
        var op = m.Text("op");
        var directory = root;
        var scope = m.Text("scope");
        if (scope.Length != 0)
        {
            var file = Path.GetFullPath(scope, root);
            if (!PathUtility.IsChildOfDirectory(root, file) || !File.Exists(file) ||
                Path.GetExtension(file).ToLowerInvariant() is not (".csproj" or ".fsproj" or ".vbproj" or ".sln" or ".slnx"))
                throw new ArgumentException("无效的 NuGet 项目范围。");
            directory = Path.GetDirectoryName(file)!;
            for (var dir = new DirectoryInfo(directory); dir != null && !Paths.Equals(dir.FullName, Path.TrimEndingDirectorySeparator(root)); dir = dir.Parent)
                RejectLink(dir.FullName);
        }

        try
        {
            ISettings Load() => Settings.LoadDefaultSettings(directory, null, new XPlatMachineWideSetting());
            var settings = Load();
            if (op == "openConfig") return Open(Config(settings, m), true);
            if (op == "sourceEdit")
            {
                Edit(settings, m);
                settings = Load();
            }
            if (op is "sources" or "sourceEdit") return Sources(settings);
            if (op is "folders" or "clear" or "openFolder") return Caches(root, directory, settings, m);

            var name = m.Text("source");
            var selected = m.TryGetProperty("sourceNames", out var names) && names.ValueKind != JsonValueKind.Null
                ? names.EnumerateArray().Select(n => n.GetString() ?? throw new ArgumentException("无效的包源名称。")).ToHashSet(Names)
                : null;
            var sources = SettingsUtility.GetEnabledSources(settings)
                .Where(s => (name.Length == 0 || Names.Equals(name, s.Name)) && (selected == null || selected.Contains(s.Name))).ToArray();
            if (sources.Length == 0 && selected == null) throw new ArgumentException("没有可用的包源，请检查源名称和启用状态。");
            DefaultCredentialServiceUtility.SetupDefaultCredentialService(Log, nonInteractive: true);
            using var deadline = op == "updates" ? new CancellationTokenSource() : new CancellationTokenSource(QueryTimeout);
            var mapping = PackageSourceMapping.GetPackageSourceMapping(settings);
            var repos = sources.Select(s => new SourceRepository(s, Repository.Provider.GetCoreV3())).ToArray();
            var options = m.TryGetProperty("settings", out var prefs) && prefs.ValueKind == JsonValueKind.Object ? prefs : default;
            var pageSize = options.ValueKind == JsonValueKind.Object && options.TryGetProperty("pageSize", out var size)
                ? Math.Clamp(size.GetInt32(), 1, 300) : 20;
            var query = new Query(mapping, repos, m.Flag("prerelease"), deadline.Token, pageSize,
                options.ValueKind == JsonValueKind.Object && options.Flag("unlisted"),
                options.ValueKind == JsonValueKind.Object && options.Flag("blob"));
            return op switch
            {
                "search" => await query.Search(m, settings, root),
                "downloads" => await query.Downloads(m.Text("id")),
                "details" => await query.Details(m.Text("id"), m.Text("version"), root, settings),
                "updates" => await query.Updates(m.GetProperty("ids").EnumerateArray().Select(x => x.GetString() ?? "")),
                _ => throw new ArgumentException("不支持的包源操作。")
            };
        }
        catch (NuGetConfigurationException) { throw new InvalidOperationException("无法读写 NuGet.Config，请检查配置格式、凭据和权限。"); }
        catch (OperationCanceledException) { throw new TimeoutException("查询 NuGet 源超时。"); }
    }

    static string Config(ISettings settings, JsonElement m)
    {
        var path = settings.GetConfigFilePaths().FirstOrDefault(p => Paths.Equals(p, m.Text("config")));
        if (path == null || !Names.Equals(Path.GetExtension(path), ".config") || !File.Exists(path))
            throw new ArgumentException("只能选择已加载的 NuGet 配置文件。");
        RejectLink(path);
        return path;
    }

    // NuGet expands %variables% in SourceItem.Value. Only show the original, unexpanded value.
    static Dictionary<string, (string File, string Url)> Origins(ISettings settings)
    {
        var origins = new Dictionary<string, (string, string)>(Names);
        foreach (var file in settings.GetConfigFilePaths())
        {
            using var reader = XmlReader.Create(file, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            var section = XDocument.Load(reader).Root?.Element("packageSources");
            if (section == null) continue;
            foreach (var add in section.Elements("add").Reverse())
                if (add.Attribute("key") is { } key && add.Attribute("value") is { } value)
                    origins.TryAdd(key.Value, (file, value.Value));
            if (section.Element("clear") != null) break;
        }
        return origins;
    }

    static string PublicLink(Uri? uri) => uri is { IsAbsoluteUri: true, Scheme: "http" or "https", UserInfo: "", Query: "", Fragment: "" }
        ? uri.AbsoluteUri : "";

    static object Sources(ISettings settings)
    {
        var origins = Origins(settings);
        var sources = new PackageSourceProvider(settings).LoadPackageSources().Select(source =>
        {
            var (config, raw) = origins.GetValueOrDefault(source.Name, ("", ""));
            var url = source.IsLocal ? raw : Uri.TryCreate(raw, UriKind.Absolute, out var uri) ? PublicLink(uri) : "";
            return new { name = source.Name, url, enabled = source.IsEnabled, insecure = source.AllowInsecureConnections, config };
        }).ToArray();
        return new { sources, configs = settings.GetConfigFilePaths() };
    }

    static void Edit(ISettings settings, JsonElement m)
    {
        var path = Config(settings, m);
        var name = m.Text("name").Trim();
        var action = m.Text("action");
        if (name.Length == 0 || name.Any(char.IsControl)) throw new ArgumentException("请输入有效的包源名称。");
        var provider = new PackageSourceProvider(Settings.LoadSpecificSettings(Path.GetDirectoryName(path)!, Path.GetFileName(path)));
        var existing = new PackageSourceProvider(settings).GetPackageSourceByName(name);
        if (action == "add")
        {
            if (existing != null || provider.GetPackageSourceByName(name) != null) throw new ArgumentException("包源名称已存在。");
        }
        else if (existing == null || !Origins(settings).TryGetValue(name, out var origin) || !Paths.Equals(origin.File, path))
            throw new ArgumentException("请刷新后选择定义此包源的配置文件。");

        switch (action)
        {
            case "remove": provider.RemovePackageSource(name); return;
            case "enable": provider.EnablePackageSource(name); return;
            case "disable": provider.DisablePackageSource(name); return;
            case "add":
            case "update":
                var url = m.Text("url").Trim();
                var insecure = m.TryGetProperty("insecure", out var allow) ? allow.GetBoolean() : existing?.AllowInsecureConnections ?? false;
                var changeEnabled = m.TryGetProperty("enabled", out var enabled);
                if (url.Length == 0 || url.Any(char.IsControl) || (url.Contains('%') && Settings.ApplyEnvironmentTransform(url) != url))
                    throw new ArgumentException("请使用不含环境变量的源地址。");
                if (!Path.IsPathFullyQualified(url))
                {
                    if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
                    {
                        if (uri.IsFile && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0)
                            url = uri.LocalPath;
                        else if (PublicLink(uri).Length == 0 || uri.Scheme == "http" && !insecure)
                            throw new ArgumentException("请使用不含凭据和查询参数的 HTTPS 地址或本地目录。使用 HTTP 需明确允许不安全连接。");
                    }
                    else if (!Directory.Exists(Path.GetFullPath(url, Path.GetDirectoryName(path)!)))
                        throw new ArgumentException("找不到本地包源目录。");
                }
                // Credentials are keyed by name, not host. Never redirect an authenticated source from the webview.
                if (existing?.Credentials != null || existing?.ClientCertificates?.Count > 0 ||
                    existing is { IsHttp: true } && PublicLink(existing.TrySourceAsUri).Length == 0 ||
                    Environment.GetEnvironmentVariable("NuGetPackageSourceCredentials_" + name) != null ||
                    settings.GetSection("packageSourceCredentials")?.Items.Any(i => Names.Equals(XmlConvert.DecodeName(i.ElementName), name)) == true)
                    throw new InvalidOperationException("此包源绑定了凭据，请直接编辑 NuGet.Config。");
                var source = action == "add" ? new PackageSource(url, name)
                    : provider.GetPackageSourceByName(name) ?? throw new ArgumentException("配置文件中找不到包源。");
                source.Source = url;
                source.AllowInsecureConnections = insecure;
                if (changeEnabled) source.IsEnabled = enabled.GetBoolean();
                if (action == "add") provider.AddPackageSource(source);
                else provider.UpdatePackageSource(source, updateCredentials: false, updateEnabled: changeEnabled);
                return;
            default: throw new ArgumentException("未知的包源编辑操作。");
        }
    }

    static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(20);

    sealed class Query(PackageSourceMapping mapping, SourceRepository[] repos, bool prerelease, CancellationToken token,
        int pageSize, bool unlisted, bool blob)
    {
        readonly ConcurrentDictionary<string, string> warnings = new(Names);
        bool Allowed(string id, string source) => !mapping.IsEnabled || mapping.GetConfiguredPackageSources(id).Contains(source, Names);
        static void ValidateId(string id)
        {
            if (!PackageIdValidator.IsValidPackageId(id)) throw new ArgumentException("无效的 NuGet 包 ID。");
        }

        // Never surface raw exception messages: feed URLs can contain credentials.
        static string Reason(Exception error)
        {
            for (Exception? e = error; e != null; e = e.InnerException)
            {
                switch (e)
                {
                    case HttpRequestException { StatusCode: { } code }:
                        return (int)code switch {
                            401 => "HTTP 401，凭据缺失或已失效",
                            403 => "HTTP 403，当前账号无权访问",
                            407 => "HTTP 407，代理要求身份验证",
                            429 => "HTTP 429，包源限流",
                            _ => $"HTTP {(int)code}"
                        };
                    case System.Security.Authentication.AuthenticationException: return "TLS 握手或证书校验失败";
                    case System.Net.Sockets.SocketException socket: return $"网络连接失败（{socket.SocketErrorCode}）";
                    case OperationCanceledException or TimeoutException: return "请求超时";
                    case UnauthorizedAccessException: return "无权读取包源或缓存目录";
                    case DirectoryNotFoundException: return "找不到包源或缓存目录";
                    case NuGetConfigurationException: return "NuGet 配置无效";
                    case Newtonsoft.Json.JsonException or XmlException: return "源返回的元数据格式无效";
                    case NotSupportedException when e.InnerException == null: return "未能加载查询资源（NotSupportedException），请检查源索引和协议";
                }
            }
            return $"读取失败（{error.GetBaseException().GetType().Name}）";
        }

        static string ProxyHint(PackageSource source)
        {
            if (!source.IsHttp || source.TrySourceAsUri is not { } uri) return "";
            var bypass = Environment.GetEnvironmentVariable("no_proxy") ?? Environment.GetEnvironmentVariable("NO_PROXY");
            if (bypass?.Split(',', StringSplitOptions.TrimEntries).Any(rule => rule.StartsWith("*.", StringComparison.Ordinal)
                && uri.Host.EndsWith(rule[1..], StringComparison.OrdinalIgnoreCase)) == true && !HttpClient.DefaultProxy.IsBypassed(uri))
                return "当前 .NET 代理未绕过此地址；NO_PROXY 子域规则请使用前导点而非 *。";
            return "";
        }

        async Task<T?> Fetch<T>(SourceRepository repo, Func<Task<T>> fetch, CancellationToken token, string stage) where T : class?
        {
            var name = repo.PackageSource.Name;
            try
            {
                if (repo.PackageSource.IsHttp && !repo.PackageSource.IsHttps && !repo.PackageSource.AllowInsecureConnections)
                {
                    warnings.TryAdd(name, $"{name}：已阻止不安全的 HTTP 源，请使用 HTTPS。");
                    return null;
                }
                // Local and network-share resources can block synchronously before returning a Task.
                return await Task.Run(fetch, token).WaitAsync(token);
            }
            catch (OperationCanceledException) { warnings.TryAdd(name, $"{name}：{stage}超时。{ProxyHint(repo.PackageSource)}"); }
            catch (Exception e) when (e is NuGetProtocolException or NuGetConfigurationException or HttpRequestException or IOException or
                UnauthorizedAccessException or InvalidDataException or InvalidOperationException or NotSupportedException or ArgumentException or FormatException or TimeoutException or
                NullReferenceException { TargetSite.DeclaringType.FullName: "NuGet.Protocol.Converters.NuGetFrameworkConverter" } or
                Newtonsoft.Json.JsonException or XmlException or NuGet.Packaging.Core.PackagingException or System.Security.Cryptography.CryptographicException)
            {
                warnings.TryAdd(name, $"{name}：{stage}失败，{Reason(e)}。{ProxyHint(repo.PackageSource)}");
            }
            return null;
        }

        record Hit(IPackageSearchMetadata Package, string Source, bool VersionOnly = false);
        public async Task<object> Downloads(string id)
        {
            ValidateId(id);
            var counts = await Task.WhenAll(repos.Where(r => r.PackageSource.IsHttp && Allowed(id, r.PackageSource.Name))
                .Select(repo => Fetch(repo, async () =>
                {
                    var search = await repo.GetResourceAsync<PackageSearchResource>(token) ?? throw new NotSupportedException();
                    var hits = await search.SearchAsync(id, new SearchFilter(prerelease), 0, 10, Log, token);
                    return hits.FirstOrDefault(p => Names.Equals(p.Identity.Id, id));
                }, token, "读取下载量")));
            var hit = counts.OfType<IPackageSearchMetadata>().MaxBy(p => p.DownloadCount);
            return new { downloads = hit?.DownloadCount, warnings = warnings.Values };
        }

        public async Task<object> Search(JsonElement m, ISettings settings, string root)
        {
            var term = m.Text("query").Trim();
            var skip = m.TryGetProperty("skip", out var n) ? n.GetInt32() : 0;
            if (skip < 0 || skip > int.MaxValue - pageSize - 1) throw new ArgumentException("无效的搜索偏移量。");
            if (repos.Length == 0) return new { packages = Array.Empty<object>(), hasMore = false, warnings = warnings.Values };
            if (term.StartsWith("T:", StringComparison.OrdinalIgnoreCase) || term.StartsWith("N:", StringComparison.OrdinalIgnoreCase))
            {
                var cache = GlobalPackages(root, settings);
                return await Task.Run(() => Symbols(cache, term, skip), token).WaitAsync(token);
            }
            bool Searchable(SourceRepository repo) => blob || repo.PackageSource.TrySourceAsUri is not { IsAbsoluteUri: true } uri ||
                !uri.Host.StartsWith("dotnetfeed", StringComparison.OrdinalIgnoreCase) || !uri.Host.Contains(".blob.", StringComparison.OrdinalIgnoreCase);
            var pages = await Task.WhenAll(repos.Where(Searchable).Select(repo => Fetch(repo, async () =>
            {
                var search = await repo.GetResourceAsync<PackageSearchResource>(token) ?? throw new NotSupportedException();
                // Local NuGet skips individual versions, not distinct package IDs.
                var local = repo.PackageSource.IsLocal;
                var matches = await search.SearchAsync(term, new SearchFilter(prerelease) { IncludeDelisted = unlisted },
                    local ? 0 : skip, (local ? skip : 0) + pageSize + 1, Log, token);
                if (local) matches = matches.GroupBy(p => p.Identity.Id, Names)
                    .Select(g => g.MaxBy(p => p.Identity.Version)!).Skip(skip).Take(pageSize + 1);
                return matches.Select(p => new Hit(p, repo.PackageSource.Name)).ToArray();
            }, token, "搜索包")));
            var packages = pages.OfType<Hit[]>().SelectMany(page => page.Take(pageSize))
                .Where(h => Allowed(h.Package.Identity.Id, h.Source))
                .GroupBy(h => h.Package.Identity.Id, Names).Select(group =>
                {
                    var h = group.MaxBy(h => h.Package.Identity.Version)!;
                    return new { id = h.Package.Identity.Id, version = h.Package.Identity.Version.ToNormalizedString(),
                        description = h.Package.Description, downloads = group.Max(x => x.Package.DownloadCount), source = h.Source,
                        sources = group.Select(hit => hit.Source).Distinct(Names) };
                });
            return new { packages, hasMore = pages.Any(p => p?.Length > pageSize), warnings = warnings.Values };
        }

        static string FrameworkLabel(NuGetFramework framework)
        {
            if (framework.IsAny) return "";
            var version = framework.Version;
            var name = framework.Framework switch
            {
                ".NETCoreApp" => version.Major >= 5 ? ".NET" : ".NET Core",
                ".NETStandard" => ".NET Standard",
                ".NETFramework" => ".NET Framework",
                _ => null
            };
            if (name == null || framework.AllFrameworkVersions) return framework.GetShortFolderName();
            var label = name + " " + version.ToString(version.Revision > 0 ? 4 : version.Build > 0 ? 3 : 2);
            return framework.HasPlatform || framework.HasProfile ? $"{label} ({framework.GetShortFolderName()})" : label;
        }

        static string Constraint(VersionRange? range)
        {
            if (range == null) return "";
            if (range.IsFloating) return range.ToNormalizedString();
            var min = range.MinVersion?.ToNormalizedString();
            var max = range.MaxVersion?.ToNormalizedString();
            if (min == max && min != null && range.IsMinInclusive && range.IsMaxInclusive) return "= " + min;
            var lower = min == null ? "" : (range.IsMinInclusive ? "≥ " : "> ") + min;
            var upper = max == null ? "" : (range.IsMaxInclusive ? "≤ " : "< ") + max;
            return lower.Length == 0 ? upper : upper.Length == 0 ? lower : lower + ", " + upper;
        }

        public async Task<object> Details(string id, string requested, string root, ISettings settings)
        {
            ValidateId(id);
            NuGetVersion? target = null;
            if (requested.Length != 0 && !NuGetVersion.TryParse(requested, out target)) throw new ArgumentException("无效的 NuGet 版本。");
            var pages = await Task.WhenAll(repos.Where(r => Allowed(id, r.PackageSource.Name)).Select(repo => Fetch(repo, async () =>
            {
                using var cache = new SourceCacheContext();
                var metadata = await repo.GetResourceAsync<PackageMetadataResource>(token) ?? throw new NotSupportedException();
                var includePrerelease = prerelease || target?.IsPrerelease == true;
                var name = repo.PackageSource.Name;
                try
                {
                    var all = await metadata.GetMetadataAsync(id, includePrerelease, unlisted || target != null, cache, Log, token);
                    return all.Where(p => p.Identity.Version == target || (unlisted || p.IsListed) && (prerelease || !p.Identity.Version.IsPrerelease))
                        .Select(p => new Hit(p, name)).ToArray();
                }
                catch (NullReferenceException e) when (e.TargetSite?.DeclaringType?.FullName == "NuGet.Protocol.Converters.NuGetFrameworkConverter")
                {
                    // A malformed framework in one registration can invalidate every version on this feed.
                    var index = await repo.GetResourceAsync<MetadataResource>(token) ?? throw new NotSupportedException();
                    var versions = await index.GetVersions(id, includePrerelease, unlisted, cache, Log, token);
                    warnings[name] = $"{name}：{id} 的框架元数据无法解析，此源仅提供版本。";
                    return versions.Where(v => v == target || prerelease || !v.IsPrerelease)
                        .Select(v => new Hit(PackageSearchMetadataBuilder.FromIdentity(new NuGet.Packaging.Core.PackageIdentity(id, v)).Build(), name, true)).ToArray();
                }
            }, token, "读取包详情")));
            var hits = pages.OfType<Hit[]>().SelectMany(page => page).OrderByDescending(h => h.Package.Identity.Version)
                .ThenBy(h => h.VersionOnly).DistinctBy(h => h.Package.Identity.Version).ToArray();
            var match = hits.FirstOrDefault(h => target == null || h.Package.Identity.Version == target);
            if (match == null) throw new InvalidOperationException("未在所选源及包源映射中找到此包或版本。" + string.Join(" ", warnings.Values));
            var p = match.Package;
            string[] installed;
            try
            {
                installed = Installed(GlobalPackages(root, settings), id.ToLowerInvariant())
                    .OrderBy(x => x.Version).Select(x => x.Dir).ToArray();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                installed = [];
                warnings[id] = $"{id}：无法读取本地安装目录。";
            }
            return new
            {
                id = p.Identity.Id, version = p.Identity.Version.ToNormalizedString(), source = match.Source, versionOnly = match.VersionOnly,
                versions = hits.Select(h => h.Package.Identity.Version.ToNormalizedString()), description = p.Description,
                authors = p.Authors, downloads = p.DownloadCount, published = p.Published, tags = p.Tags, installed,
                license = p.LicenseMetadata?.License, licenseUrl = PublicLink(p.LicenseUrl), projectUrl = PublicLink(p.ProjectUrl),
                dependencies = (p.DependencySets ?? []).OrderBy(group => group.TargetFramework.Framework, StringComparer.Ordinal)
                    .ThenByDescending(group => group.TargetFramework.Version).Select(group => new { framework = FrameworkLabel(group.TargetFramework),
                    packages = group.Packages.Select(dep => new { id = dep.Id, range = Constraint(dep.VersionRange) }) }),
                vulnerabilities = (p.Vulnerabilities ?? []).Select(v => $"{(PackageVulnerabilitySeverity)v.Severity} {PublicLink(v.AdvisoryUrl)}".TrimEnd()),
                warnings = warnings.Values
            };
        }

        public async Task<object> Updates(IEnumerable<string> ids)
        {
            var offers = new ConcurrentBag<(string Id, NuGetVersion Version, int Index)>();
            var unavailable = new ConcurrentBag<string>();
            var unique = ids.Distinct(Names).ToArray();
            foreach (var id in unique) ValidateId(id);
            // A slow service index must not occupy the workers for other feeds.
            await Task.WhenAll(repos.Select(async (repo, i) =>
            {
                var name = repo.PackageSource.Name;
                var allowed = mapping.IsEnabled ? unique.Where(id => Allowed(id, name)).ToArray() : unique;
                if (allowed.Length == 0) return;
                using var deadline = new CancellationTokenSource(QueryTimeout);
                var ct = deadline.Token;
                var lookup = await Fetch(repo, async () =>
                {
                    MetadataResource? metadata;
                    try { metadata = await repo.GetResourceAsync<MetadataResource>(ct); }
                    catch (NotSupportedException) { metadata = null; }
                    var flat = metadata == null ? await repo.GetResourceAsync<FindPackageByIdResource>(ct) : null;
                    if (metadata == null && flat == null) throw new NotSupportedException();
                    return new { metadata, flat };
                }, ct, "加载版本索引和备用查询资源");
                if (lookup == null)
                {
                    unavailable.Add(name);
                    return;
                }

                var options = new ParallelOptions { MaxDegreeOfParallelism = 6 };
                await Parallel.ForEachAsync(allowed, options, async (id, _) =>
                {
                    using var timeout = new CancellationTokenSource(QueryTimeout);
                    var token = timeout.Token;
                    var v = await Fetch(repo, async () =>
                    {
                        using var cache = new SourceCacheContext();
                        if (lookup.metadata != null)
                        {
                            try { return await lookup.metadata.GetLatestVersion(id, prerelease, unlisted, cache, Log, token); }
                            catch (NotSupportedException) { /* Some v3 feeds expose only the flat container. */ }
                        }
                        var flat = lookup.flat ?? await repo.GetResourceAsync<FindPackageByIdResource>(token)
                            ?? throw new NotSupportedException();
                        var versions = await flat.GetAllVersionsAsync(id, cache, Log, token);
                        return versions.Where(v => prerelease || !v.IsPrerelease).Max();
                    }, token, $"查询 {id} 版本");
                    if (v != null) offers.Add((id, v, i));
                });
            }));
            var packages = offers.OrderBy(o => o.Index).GroupBy(o => o.Id, Names).Select(group =>
            {
                var best = group.MaxBy(o => o.Version);
                return new { id = group.Key, version = best.Version.ToNormalizedString(), source = repos[best.Index].PackageSource.Name,
                    sources = group.Select(o => repos[o.Index].PackageSource.Name) };
            });
            return new { packages, unavailable, warnings = warnings.Values };
        }

        // NuGet search doesn't index symbols. Inspect public metadata from restored assemblies without loading code.
        object Symbols(string cache, string query, int skip)
        {
            var term = query[2..].Trim();
            if (term.Length == 0) throw new ArgumentException("请输入类型或命名空间。");
            var matches = new List<object>();
            string? matched = null;
            foreach (var (dir, id, version) in Installed(cache).Where(p => prerelease || !p.Version.IsPrerelease)
                .OrderBy(p => p.Id, Names).ThenByDescending(p => p.Version))
            {
                token.ThrowIfCancellationRequested();
                if (Names.Equals(matched, id)) continue;
                try
                {
                    var origin = NupkgMetadataFileFormat.Read(Path.Combine(dir, ".nupkg.metadata"), Log)?.Source;
                    var sources = repos.Where(r => Paths.Equals(r.PackageSource.Source, origin))
                        .Select(r => r.PackageSource.Name).Where(name => Allowed(id, name)).ToArray();
                    if (sources.Length == 0) continue;
                    var symbol = FindSymbol(dir, term, char.ToUpperInvariant(query[0]) == 'T');
                    if (symbol == null) continue;
                    matched = id;
                    if (skip-- > 0) continue;
                    if (matches.Count == pageSize) return new { packages = matches, hasMore = true, warnings = warnings.Values };
                    matches.Add(new { id, version = version.ToNormalizedString(), description = symbol, downloads = 0, source = sources[0], sources });
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or Newtonsoft.Json.JsonException)
                {
                    warnings[id] = $"{id}：无法读取本地包元数据。";
                }
            }
            return new { packages = matches, hasMore = false, warnings = warnings.Values };
        }

        string? FindSymbol(string dir, string term, bool type)
        {
            var qualified = type && term.Contains('.');
            foreach (var folder in new[] { "ref", "lib" })
            {
                var path = Path.Combine(dir, folder);
                if (!Directory.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) continue;
                foreach (var dll in Directory.EnumerateFiles(path, "*.dll", Recursive))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        using var pe = new PEReader(File.OpenRead(dll));
                        if (!pe.HasMetadata) continue;
                        var reader = pe.GetMetadataReader();
                        foreach (var handle in reader.TypeDefinitions)
                        {
                            var def = reader.GetTypeDefinition(handle);
                            if ((def.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public) continue;
                            var value = reader.GetString(type ? def.Name : def.Namespace);
                            if (qualified) value = $"{reader.GetString(def.Namespace)}.{value}";
                            if (value.Contains(term, StringComparison.OrdinalIgnoreCase))
                                return type && !qualified ? $"{reader.GetString(def.Namespace)}.{value}" : value;
                        }
                    }
                    catch (BadImageFormatException) { continue; }
                }
            }
            return null;
        }
    }

    static readonly EnumerationOptions Recursive = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
    static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("不允许通过链接访问 NuGet 配置或缓存。");
    }

    static string GlobalPackages(string root, ISettings settings)
    {
        var path = Path.GetFullPath(SettingsUtility.GetGlobalPackagesFolder(settings));
        var trusted = SettingsUtility.GetGlobalPackagesFolder(Settings.LoadDefaultSettings(null, null, new XPlatMachineWideSetting()));
        // A workspace NuGet.Config can otherwise turn a cache operation into a recursive delete anywhere.
        if (!Paths.Equals(path, trusted))
        {
            if (!PathUtility.IsChildOfDirectory(root, path)) throw new InvalidOperationException("工作区自定义包缓存位于项目之外，请使用 NuGet CLI 管理。");
            for (var dir = new DirectoryInfo(path); dir != null && !Paths.Equals(dir.FullName, Path.TrimEndingDirectorySeparator(root)); dir = dir.Parent)
                if (dir.Exists) RejectLink(dir.FullName);
        }
        return path;
    }

    static IEnumerable<(string Dir, string Id, NuGetVersion Version)> Installed(string path, string pattern = "*")
    {
        if (!Directory.Exists(path)) yield break;
        RejectLink(path);
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var id in new DirectoryInfo(path).EnumerateDirectories(pattern, options))
            if (PackageIdValidator.IsValidPackageId(id.Name))
                foreach (var version in id.EnumerateDirectories("*", options))
                    if (NuGetVersion.TryParse(version.Name, out var v) && File.Exists(Path.Combine(version.FullName, ".nupkg.metadata")) &&
                        File.Exists(Path.Combine(version.FullName, id.Name + ".nuspec")))
                    {
                        RejectLink(Path.Combine(version.FullName, ".nupkg.metadata"));
                        yield return (version.FullName, id.Name, v);
                    }
    }

    static object Caches(string root, string directory, ISettings settings, JsonElement m)
    {
        const string global = "global-packages";
        var paths = new Dictionary<string, (string Path, bool Clearable)> {
            [global] = (GlobalPackages(root, settings), true), ["http-cache"] = (SettingsUtility.GetHttpCacheFolder(), true),
            ["temp"] = (NuGetEnvironment.GetFolderPath(NuGetFolderPath.Temp), true), ["plugins-cache"] = (SettingsUtility.GetPluginsCacheFolder(), true),
            ["local-packages"] = (Path.Combine(directory, "packages"), false)
        };
        void AddSettings(string name, NuGetFolderPath folder)
        {
            var path = NuGetEnvironment.GetFolderPath(folder);
            if (!string.IsNullOrEmpty(path)) paths.Add(name, (path, false));
        }
        AddSettings("NuGetHome", NuGetFolderPath.NuGetHome);
        AddSettings("UserSettings", NuGetFolderPath.UserSettingsDirectory);
        AddSettings("MachineSettingsBaseDir", NuGetFolderPath.MachineWideSettingsBaseDirectory);
        AddSettings("MachineConfigDir", NuGetFolderPath.MachineWideConfigDirectory);
        string Known(string name, bool clear = false)
        {
            if (!paths.TryGetValue(name, out var entry)) throw new ArgumentException("未知的 NuGet 缓存。");
            if (clear && !entry.Clearable) throw new ArgumentException("不能清除此 NuGet 目录。");
            var path = entry.Path;
            var dir = new DirectoryInfo(path);
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (dir.Parent == null || PathUtility.IsChildOfDirectory(dir.FullName, root) || Paths.Equals(dir.FullName, Path.TrimEndingDirectorySeparator(root)) ||
                Paths.Equals(dir.FullName, home) || PathUtility.IsChildOfDirectory(dir.FullName, home) ||
                Paths.Equals(dir.FullName, Path.TrimEndingDirectorySeparator(Path.GetTempPath()))) throw new ArgumentException("不安全的缓存目录。");
            if (dir.Exists) RejectLink(path);
            return path;
        }
        if (m.Text("op") == "openFolder") return Open(Known(m.Text("name")), false);
        if (m.Text("op") == "clear")
        {
            var names = m.GetProperty("names").EnumerateArray().Select(n => n.GetString() ?? "").Distinct().ToArray();
            foreach (var name in names) Known(name, clear: true);
            foreach (var name in names)
            {
                var path = paths[name].Path;
                if (!Directory.Exists(path)) continue;
                if (name != global) { Directory.Delete(path, recursive: true); continue; }
                var resolver = new VersionFolderPathResolver(path);
                foreach (var (dir, id, version) in Installed(path))
                {
                    var package = resolver.GetPackageFilePath(id, version);
                    ConcurrencyUtilities.ExecuteWithFileLocked(package, () =>
                    {
                        File.Delete(Path.Combine(dir, ".nupkg.metadata"));
                        Directory.Delete(dir, recursive: true);
                    });
                }
            }
        }
        var quick = m.Flag("quick");
        var folders = paths.Keys.Select(name =>
        {
            var clearable = paths[name].Clearable;
            var path = paths[name].Path;
            long? bytes = null;
            if (!quick && (clearable || name == "local-packages"))
                bytes = Directory.Exists(Known(name)) ? new DirectoryInfo(path).EnumerateFiles("*", Recursive).Sum(f => f.Length) : 0;
            return new { name, path, bytes, clearable };
        }).ToArray();
        return new { folders };
    }

    static object Open(string path, bool config)
    {
        if (!config && !Directory.Exists(path)) throw new DirectoryNotFoundException("缓存目录尚未创建。");
        var program = OperatingSystem.IsWindows()
            ? config ? Path.Combine(Environment.SystemDirectory, "notepad.exe") : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")
            : OperatingSystem.IsMacOS() ? "/usr/bin/open" : "/usr/bin/xdg-open";
        // The viewer must not inherit the bridge's JSON pipe or hold the caller open.
        var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (config && OperatingSystem.IsMacOS()) start.ArgumentList.Add("-t");
        start.ArgumentList.Add(path);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动系统查看器。");
        return new { log = $"已请求打开 {path}" };
    }
}

# NuGet Manager for OpenIDEA

Manage NuGet packages across a solution or for a single project. Search configured feeds, inspect dependency chains, compare installed versions and preview package changes before applying them.

Install the signed `.oiplugin` from [Releases](https://github.com/shamork/openidea-nuget-manager/releases). You need the **.NET 10 SDK** on `PATH`, not just the runtime. The helper loads NuGet libraries from a 10.x SDK, even if a newer SDK is installed alongside it.

Right-click a `.csproj`, `.fsproj` or `.vbproj` and choose **Manage NuGet Packages…** for that project. Use **Manage NuGet Packages for Solution…** on a `.sln` or `.slnx`, or from **Tools**, for solution-wide operations. Legacy `packages.config` projects are view-only.

## Permissions and trust

**Use only with trusted projects and package sources.** The helper runs with your OS account's permissions, outside the WebAssembly sandbox. Restore can execute project-supplied MSBuild logic. Review the affected projects and keep your changes under version control.

| Permission | Why it is needed |
| --- | --- |
| `project.read` | Identify the open workspace root and resolve the selected project or solution. |
| `events` | Subscribe to IDE settings changes so the panel can apply updated preferences. |
| `process:dotnet` | Runs the bundled, versioned `NugetBridge` DLL with `dotnet` in the project context. The helper reads and edits package references and NuGet settings, queries feeds, manages caches, runs `dotnet restore` and opens selected folders or configs in an OS viewer. |

The plugin extracts the bundled helper DLL and runtime configuration into its plugin directory. It passes requests as JSON over standard input, not as shell commands.

## What runs when

- **Open or refresh the panel, search, inspect details or check for updates:** the helper reads project files, restore assets, NuGet settings and caches. Feed queries may send package IDs or search terms to configured sources and use configured credentials, including for private feeds.
- **Install, update, consolidate or remove packages:** preview the proposed edits first. Applying them changes project `PackageReference` entries or shared `Directory.Packages.props` and runs `dotnet restore`. A central version change can affect other projects.
- **Package Manager Console (PMC):** `Get-Package` and `Find-Package` query packages. `Install-Package`, `Update-Package` and `Uninstall-Package` propose changes for the same preview and approval flow. The console does not evaluate PowerShell or run arbitrary commands.
- **Restore or Force Restore:** runs `dotnet restore` for the targeted projects. This can download packages and update generated assets, caches and lock files.
- **Manage package sources:** adding, editing, enabling, disabling or removing a source writes NuGet configuration. Check the configuration scope: user-level changes affect other solutions too.
- **Clear caches:** deletes selected cached data (global packages, HTTP, temporary or plugin caches). Other projects may need to download packages again.
- **Open folder or configuration:** launches the system folder viewer or text editor for the selected NuGet directory or configuration file. Opening a config does not itself edit it.

## Build from source

Use Rust with edition 2024 support and the .NET 10 SDK selected for the build. Cargo fetches the [OpenIDEA SDK](https://github.com/l0ng-ai/openidea/tree/v0.1.60/sdk/rust/openidea-plugin) at the revision recorded in `Cargo.lock`. `build.rs` builds the helper before Rust embeds it.

```sh
rustup target add wasm32-wasip2
cargo test --locked
cargo build --locked --release --target wasm32-wasip2
mkdir -p dist
cp target/wasm32-wasip2/release/nuget_manager.wasm dist/plugin.wasm
```

The last step puts the module at the path declared in `plugin.toml`. It does not sign or publish a release.

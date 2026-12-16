use openidea_plugin::{
    Context, Error, Event, EventKind, Invocation, Plugin, host, register_plugin,
    views::{View, ViewEvent, Viewport, Views},
};
use serde_json::{Value, json};
use std::collections::HashMap;

const VIEW: &str = "nuget-manager";
const DLL: &[u8] = include_bytes!("../helper/bin/Release/net10.0/NugetBridge.dll");
const CONFIG: &[u8] =
    include_bytes!("../helper/bin/Release/net10.0/NugetBridge.runtimeconfig.json");

fn send(msg: Value) -> Result<(), Error> {
    host::post_view_message(VIEW, &msg.to_string())
}

fn deploy() -> Result<String, Error> {
    let folder = host::fs::plugin_dir()?;
    let base = format!("{folder}/NugetBridge-{}", env!("CARGO_PKG_VERSION"));
    for (suffix, bytes) in [("dll", DLL), ("runtimeconfig.json", CONFIG)] {
        let path = format!("{base}.{suffix}");
        if host::fs::read_bytes(&path).as_deref() != Ok(bytes) {
            host::fs::write_bytes(&path, bytes)?;
        }
    }
    Ok(format!("{base}.dll"))
}

struct Job {
    op: String,
    child: host::Child,
    output: String,
    error: String,
}

impl Job {
    fn poll(&mut self) -> Result<Option<Value>, Error> {
        let chunk = self.child.poll(512 * 1024)?;
        self.output.push_str(&chunk.stdout);
        if self.error.len() < 4096 {
            self.error.push_str(&chunk.stderr);
        }
        if self.output.len() > 16 * 1024 * 1024 {
            return Err("NuGet 响应过大，请缩小范围。".into());
        }
        match chunk.status {
            None => Ok(None),
            Some(0) => serde_json::from_str(&self.output)
                .map(Some)
                .map_err(|e| Error::Failed(format!("NuGet 响应格式错误：{e}"))),
            Some(code) => Err(Error::Failed(format!(
                "NuGet 助手退出 ({code})，请检查 .NET 10 SDK。{}",
                self.error.lines().next().unwrap_or_default()
            ))),
        }
    }
}

#[derive(Default)]
struct Manager {
    scope: String,
    helper: Option<String>,
    jobs: HashMap<u64, Job>,
}

fn mutation(op: &str) -> bool {
    matches!(op, "apply" | "restore" | "sourceEdit" | "clear")
}

fn settings() -> Value {
    let mut values = json!({});
    for key in [
        "prerelease", "unlisted", "blob", "pageSize", "smart", "force", "implicit",
        "expandInfo", "expandDeps",
    ] {
        if let Some(raw) = host::setting(key)
            && let Ok(value) = serde_json::from_str(&raw)
        {
            values[key] = value;
        }
    }
    values
}

impl Manager {
    fn init(&self) -> Result<(), Error> {
        send(json!({"op":"init", "scope":self.scope, "locale":host::locale(), "settings":settings()}))
    }

    fn start(&mut self, ctx: &Invocation, seq: u64, op: &str, mut msg: Value) -> Result<(), Error> {
        if self.jobs.contains_key(&seq) {
            return Err("重复的请求编号".into());
        }
        if mutation(op) && self.jobs.values().any(|j| mutation(&j.op)) {
            return Err("正在写入或还原，请稍后重试。".into());
        }
        let project = ctx.project().ok_or("请先打开项目。")?;
        msg["root"] = json!(project.root()?);
        if self.helper.is_none() {
            self.helper = Some(deploy()?);
        }
        let cmd = host::Command::new("dotnet").arg(self.helper.as_ref().unwrap());
        let child = host::start_stream(&cmd, Some(&project), None)?;
        child.write(&msg.to_string())?;
        child.close_stdin()?;
        self.jobs.insert(
            seq,
            Job {
                op: op.to_owned(),
                child,
                output: String::new(),
                error: String::new(),
            },
        );
        Ok(())
    }

    fn message(&mut self, ctx: &Invocation, raw: &str) -> Result<(), Error> {
        let msg: Value = serde_json::from_str(raw).map_err(|e| Error::Invalid(e.to_string()))?;
        let op = msg["op"].as_str().ok_or("缺少操作")?.to_owned();
        if op == "openLink" {
            return host::open_url(msg["url"].as_str().ok_or("缺少链接")?);
        }
        if op == "ready" {
            self.jobs.retain(|_, j| mutation(&j.op));
            self.init()?;
            for seq in self.jobs.keys() {
                send(json!({"op":"pending","seq":seq}))?;
            }
            return Ok(());
        }
        let seq = msg["seq"].as_u64().ok_or("缺少请求编号")?;
        if op == "openSettings" {
            let result = host::open_settings(None);
            return send(json!({"op":op, "seq":seq, "error":result.err().map(|e| e.to_string())}));
        }
        if op != "poll"
            && let Err(e) = self.start(ctx, seq, &op, msg)
        {
            return send(json!({"op":op,"seq":seq,"error":e.to_string()}));
        }
        let Some(job) = self.jobs.get_mut(&seq) else {
            return Ok(());
        };
        let mut reply = match job.poll() {
            Ok(None) => return send(json!({"op":"pending","seq":seq})),
            Ok(Some(result)) => result,
            Err(e) => json!({"error":e.to_string()}),
        };
        reply["op"] = json!(job.op);
        reply["seq"] = json!(seq);
        self.jobs.remove(&seq);
        send(reply)
    }
}

fn relative(root: &str, path: &str) -> String {
    let root = root.replace('\\', "/");
    let path = path.replace('\\', "/");
    path.strip_prefix(root.trim_end_matches('/'))
        .and_then(|p| p.strip_prefix('/'))
        .unwrap_or_default()
        .to_string()
}

impl Plugin for Manager {
    fn activate(&mut self, _: &Context) -> Result<(), Error> {
        host::subscribe(EventKind::SettingsChanged)
    }

    fn handle_events(&mut self, events: &[Event], _: &Invocation) {
        if events.iter().any(|e| matches!(e, Event::Other { kind, .. } if kind == "settings-changed")) {
            // A closed view reads the current settings on its next ready message.
            let _ = send(json!({"op":"settingsChanged", "settings":settings()}));
        }
    }

    fn run_command(
        &mut self,
        id: &str,
        ctx: &Invocation,
        _: Option<&str>,
    ) -> Result<Option<String>, Error> {
        if !matches!(id, "manage" | "manage-solution") {
            return Err(Error::NotFound(id.into()));
        }
        let root = ctx.project().ok_or("请先打开项目。")?.root()?;
        self.scope = ctx
            .selected_paths()
            .first()
            .map(|p| relative(&root, p))
            .unwrap_or_default();
        host::reveal_view(VIEW)?;
        self.init()?;
        Ok(None)
    }
}
impl Views for Manager {
    fn render(&mut self, _: &str, _: Option<Viewport>, _: &Invocation) -> Result<View, Error> {
        Ok(View::message("NuGet Manager"))
    }
    fn handle(&mut self, _: &str, event: ViewEvent, ctx: &Invocation) -> Result<(), Error> {
        if let ViewEvent::Message(raw) = event {
            self.message(ctx, &raw)?;
        }
        Ok(())
    }
}
register_plugin!(Manager, views);

#[cfg(test)]
mod tests {
    use super::*;
    use openidea_plugin::mock::MockHost;

    #[test]
    fn context_menu_replaces_scope_and_uses_current_ide_language() {
        let h = MockHost::install();
        let mut manager = Manager::default();
        for (id, path, lang) in [
            ("manage", "src/Dao.csproj", "zh-CN"),
            ("manage-solution", "Demo.sln", "en"),
            ("manage-solution", "Demo.slnx", "zh"),
        ] {
            h.select_paths(&[&format!("/project/{path}")]);
            h.set_locale(lang);
            manager.run_command(id, &h.invocation(), None).unwrap();
            let msg: Value = serde_json::from_str(&h.view_messages().last().unwrap().1).unwrap();
            assert_eq!(msg["scope"], path);
            assert_eq!(msg["locale"], lang);
        }
    }

    #[test]
    fn gear_opens_own_settings_node_and_applies_effective_values() {
        let h = MockHost::install();
        let mut manager = Manager::default();
        manager.message(&h.invocation(), r#"{"op":"openSettings","seq":2}"#).unwrap();
        assert_eq!(h.opened_settings(), [None]);
        h.set_setting("pageSize", "50");
        manager.handle_events(&[Event::Other {
            kind: "settings-changed".into(),
            data: r#"["pageSize"]"#.into(),
        }], &h.invocation());
        let msg: Value = serde_json::from_str(&h.view_messages().last().unwrap().1).unwrap();
        assert_eq!(msg["op"], "settingsChanged");
        assert_eq!(msg["settings"]["pageSize"], 50);
        h.set_setting("pageSize", "12");
        Manager::default().init().unwrap();
        let msg: Value = serde_json::from_str(&h.view_messages().last().unwrap().1).unwrap();
        assert_eq!(msg["settings"]["pageSize"], 12);
    }

    #[test]
    fn package_links_use_browser_not_local_files() {
        let h = MockHost::install();
        let mut manager = Manager::default();
        for (url, allowed) in [("https://www.nuget.org/packages/Dapper", true), ("file:///a", false)] {
            let msg = json!({"op":"openLink", "url":url});
            assert_eq!(manager.message(&h.invocation(), &msg.to_string()).is_ok(), allowed);
        }
        assert_eq!(h.opened_urls(), ["https://www.nuget.org/packages/Dapper"]);
    }

    #[test]
    fn unavailable_process_grant_returns_error_to_requester() {
        let h = MockHost::install().with_capabilities(&["project.read"]);
        let mut manager = Manager::default();
        manager
            .message(&h.invocation(), r#"{"op":"scan","seq":3}"#)
            .unwrap();
        let reply: Value = serde_json::from_str(&h.view_messages().last().unwrap().1).unwrap();
        assert_eq!(reply["seq"], 3);
        assert!(reply["error"].as_str().unwrap().contains("dotnet"));
    }

    #[test]
    fn overlapping_mutations_cannot_start_a_second_writer() {
        let h = MockHost::install().with_capabilities(&["project.read", "process:dotnet"]);
        let mut manager = Manager::default();
        let ctx = h.invocation();
        manager
            .message(&ctx, r#"{"op":"restore","seq":1,"root":"/other"}"#)
            .unwrap();
        manager.message(&ctx, r#"{"op":"apply","seq":2}"#).unwrap();
        let reply: Value = serde_json::from_str(&h.view_messages().last().unwrap().1).unwrap();
        assert_eq!(reply["seq"], 2);
        assert!(reply["error"].as_str().unwrap().contains("还原"));
        assert!(
            manager.jobs[&1].output.contains("/project")
                && !manager.jobs[&1].output.contains("/other")
        );
    }

    #[test]
    fn scope_is_relative_to_the_invoking_project() {
        assert_eq!(
            relative(r"D:\src\", "D:/src/My App/A.csproj"),
            "My App/A.csproj"
        );
        assert_eq!(relative("/work", "/workspace/Test.sln"), "");
        assert_eq!(relative("/", "/Test.slnx"), "Test.slnx");
    }
}

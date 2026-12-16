use std::process::Command;

fn main() {
    for entry in std::fs::read_dir("helper").unwrap() {
        let path = entry.unwrap().path();
        if path.is_file() {
            println!("cargo:rerun-if-changed={}", path.display());
        }
    }
    let status = Command::new("dotnet")
        .args([
            "build",
            "helper/NugetBridge.csproj",
            "-c",
            "Release",
            "--nologo",
        ])
        .status()
        .expect("需要 .NET 10 SDK");
    assert!(status.success(), "NuGet helper build failed");
}

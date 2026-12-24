use std::io::{BufRead, BufReader};
use std::net::TcpListener;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::sync::Mutex;
use std::thread;
use tauri::Manager;

/// 传给 .NET sidecar，声明 Tauri 的用户级应用数据目录（其下再放 Data/）。
/// 普通 Web / 命令行启动不会设置它，因此仍使用应用目录下的 Data/ 或 Data:RootPath。
const APP_DATA_DIR_ENV: &str = "SHIMMER_TAURI_APP_DATA_DIR";

struct ServerState {
    child: Mutex<Option<Child>>,
}

fn main() {
    run()
}

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    tauri::Builder::default()
        .plugin(tauri_plugin_shell::init())
        .manage(ServerState {
            child: Mutex::new(None),
        })
        .setup(|app| {
            let window = app.get_webview_window("main").unwrap();

            match find_server_binary(app) {
                Some(exe_path) => {
                    println!("[ShimmerChat] Starting server: {}", exe_path.display());

                    match resolve_app_data_dir(app) {
                        Ok(app_data_dir) => {
                            println!("[ShimmerChat] User data directory: {}", app_data_dir.display());

                            match spawn_server(&exe_path, &app_data_dir) {
                                Ok((child, port)) => {
                                    println!("[ShimmerChat] Server ready on port {}", port);
                                    let state = app.state::<ServerState>();
                                    *state.child.lock().unwrap() = Some(child);

                                    let url = format!("http://127.0.0.1:{}", port);
                                    window
                                        .eval(&format!("window.location.replace('{}')", url))
                                        .ok();
                                }
                                Err(e) => {
                                    eprintln!("[ShimmerChat] Failed to start server: {}", e);
                                    show_error(&window, &e);
                                }
                            }
                        }
                        Err(e) => {
                            eprintln!("[ShimmerChat] Failed to resolve user data directory: {}", e);
                            show_error(&window, &e);
                        }
                    }
                }
                None => {
                    println!("[ShimmerChat] No bundled server, assuming dev mode on :26735");
                    window
                        .eval("window.location.replace('http://127.0.0.1:26735')")
                        .ok();
                }
            }

            Ok(())
        })
        .on_window_event(|window, event| {
            if let tauri::WindowEvent::Destroyed = event {
                let state = window.state::<ServerState>();
                let mut guard = state.child.lock().unwrap();
                if let Some(mut child) = guard.take() {
                    println!("[ShimmerChat] Stopping server...");
                    let _ = child.kill();
                    let _ = child.wait();
                }
            }
        })
        .run(tauri::generate_context!())
        .expect("error while running ShimmerChat");
}

fn show_error(window: &tauri::WebviewWindow, msg: &str) {
    let safe = msg
        .replace('\\', "\\\\")
        .replace('\'', "\\'")
        .replace('\n', "\\n");
    let js = format!(
        "document.body.innerHTML = '<div style=\"text-align:center;padding:40px;font-family:sans-serif;color:#e0e0e0;background:#1a1a2e;height:100vh;\"><h2>Failed to start server</h2><pre style=\"color:#f88;margin-top:20px;text-align:left;max-width:600px;margin-left:auto;margin-right:auto;\">{}</pre></div>'",
        safe
    );
    window.eval(&js).ok();
}

fn server_exe_name() -> &'static str {
    if cfg!(target_os = "windows") {
        "ShimmerChat.exe"
    } else {
        "ShimmerChat"
    }
}

fn find_server_binary(app: &tauri::App) -> Option<std::path::PathBuf> {
    let name = server_exe_name();

    // Production: bundled resources
    if let Ok(resource_dir) = app.path().resource_dir() {
        let bundled = resource_dir.join("shimmer-server").join(name);
        if bundled.exists() {
            return Some(bundled);
        }
    }

    // Side-by-side with the Tauri exe
    if let Ok(current_exe) = std::env::current_exe() {
        if let Some(exe_dir) = current_exe.parent() {
            let sidecar = exe_dir.join("shimmer-server").join(name);
            if sidecar.exists() {
                return Some(sidecar);
            }
        }
    }

    // Dev: look in src-tauri/binaries
    if let Ok(cwd) = std::env::current_dir() {
        let dev_path = cwd.join("binaries").join("shimmer-server").join(name);
        if dev_path.exists() {
            return Some(dev_path);
        }
    }

    None
}

/// Tauri 用户级应用数据目录（Linux 为 `$XDG_DATA_HOME/com.shimmerchat.desktop` 或
/// `~/.local/share/com.shimmerchat.desktop`）。Linux 安装目录只读，所以数据必须落到用户目录。
/// 路径无法解析时显式报错，绝不回退到只读的安装目录。
fn resolve_app_data_dir(app: &tauri::App) -> Result<PathBuf, String> {
    let dir = app
        .path()
        .app_local_data_dir()
        .map_err(|e| format!("Cannot resolve user data directory: {}", e))?;

    if !dir.is_absolute() {
        return Err(format!(
            "User data directory is not absolute: {}",
            dir.display()
        ));
    }

    Ok(dir)
}

fn spawn_server(exe_path: &Path, app_data_dir: &Path) -> Result<(Child, u16), String> {
    let working_dir = exe_path.parent().unwrap_or(Path::new("."));

    // 让 OS 分配一个空闲端口，再传给 .NET sidecar（通过 ASPNETCORE_URLS），
    // .NET 侧无需任何端口逻辑：收到就绑定该端口，没收到则走 appsettings 默认。
    let port = pick_free_port()?;
    let url = format!("http://127.0.0.1:{}", port);
    println!("[ShimmerChat] Reserved port {} for sidecar", port);

    let mut child = Command::new(exe_path)
        .current_dir(working_dir)
        .env("ASPNETCORE_URLS", &url)
        .env(APP_DATA_DIR_ENV, app_data_dir)
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()
        .map_err(|e| format!("Cannot spawn server: {}", e))?;

    let stdout = child.stdout.take().ok_or("No stdout pipe")?;
    let stderr = child.stderr.take().ok_or("No stderr pipe")?;

    // Drain stderr in background so it doesn't block
    thread::spawn(move || {
        for line in BufReader::new(stderr).lines() {
            if let Ok(l) = line {
                eprintln!("[server] {}", l);
            }
        }
    });

    // 等待 .NET 发出 SHIMMER_READY 作为就绪信号（端口已由我们指定，无需解析）
    let mut reader = BufReader::new(stdout);
    let mut line = String::new();

    loop {
        // Check if process died
        match child.try_wait() {
            Ok(Some(status)) => {
                return Err(format!(
                    "Server exited with status {} before emitting SHIMMER_READY",
                    status
                ));
            }
            Err(e) => {
                return Err(format!("Server process error: {}", e));
            }
            Ok(None) => {}
        }

        line.clear();
        match reader.read_line(&mut line) {
            Ok(0) => {
                return Err("Server stdout closed before SHIMMER_READY".into());
            }
            Ok(_) => {
                print!("[server] {}", line);

                if line.trim().starts_with("SHIMMER_READY:") {
                    return Ok((child, port));
                }
            }
            Err(e) => {
                return Err(format!("Error reading server stdout: {}", e));
            }
        }
    }
}

/// 绑定 127.0.0.1:0 让 OS 分配空闲端口，立即释放供 sidecar 使用。
/// 存在极小的 TOCTOU 竞态窗口，但 sidecar 紧随其后启动，实践中可接受。
fn pick_free_port() -> Result<u16, String> {
    let listener = TcpListener::bind("127.0.0.1:0")
        .map_err(|e| format!("Cannot bind to find free port: {}", e))?;
    let port = listener
        .local_addr()
        .map_err(|e| format!("Cannot get local addr: {}", e))?
        .port();
    drop(listener);
    Ok(port)
}

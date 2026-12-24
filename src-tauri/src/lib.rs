//! Tauri shell for OpenReplay: commands, tray icon, window orchestration for
//! the HUD overlay and save toast, and glue between the engine and the UI.

mod logger;

use std::path::PathBuf;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};

use openreplay_core::audio::{self, AudioDeviceInfo};
use openreplay_core::capture::{self, MonitorInfo};
use openreplay_core::clips::{self, ClipMeta};
use openreplay_core::config::{self, AppConfig};
use openreplay_core::engine::{Engine, EngineEvent, EngineStatus};
use openreplay_core::ffmpeg;
use openreplay_core::winutil;
use parking_lot::Mutex;
use serde::{Deserialize, Serialize};
use tauri::menu::{Menu, MenuItem, PredefinedMenuItem};
use tauri::tray::{MouseButton, MouseButtonState, TrayIconBuilder, TrayIconEvent};
use tauri::{AppHandle, Emitter, LogicalSize, Manager, PhysicalPosition, RunEvent, State, WebviewWindow};

/// Logical size of the HUD overlay in controls mode.
const OVERLAY_W: f64 = 760.0;
const OVERLAY_H: f64 = 500.0;
/// Logical size of the HUD overlay in pinned mini-pill mode.
const PILL_W: f64 = 680.0;
const PILL_H: f64 = 64.0;
/// Logical size of the toast notification.
const TOAST_W: f64 = 372.0;
const TOAST_H: f64 = 104.0;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "lowercase")]
enum OverlayMode {
    #[default]
    Hidden,
    Controls,
    Pill,
}

#[derive(Default)]
struct OverlayController {
    mode: Mutex<OverlayMode>,
}

#[derive(Clone)]
struct AppState {
    engine: Arc<Engine>,
    overlay: Arc<OverlayController>,
    data_dir: PathBuf,
    shutting_down: Arc<AtomicBool>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(tag = "kind", rename_all = "camelCase")]
enum ToastPayload {
    Saved { clip: ClipMeta },
    Error { message: String },
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
struct AppInfo {
    version: String,
    ffmpeg_path: Option<String>,
    ffmpeg_version: Option<String>,
    config_path: String,
    data_dir: String,
}

// ---------------------------------------------------------------------------
// Window placement & overlay state machine
// ---------------------------------------------------------------------------

/// Finds the monitor that currently contains the mouse cursor, falling back to
/// the primary monitor. Used so the HUD and toast appear on the monitor the
/// user is actually playing on.
fn target_monitor(win: &WebviewWindow) -> Option<tauri::Monitor> {
    if let Ok(cursor) = win.cursor_position() {
        if let Ok(monitors) = win.available_monitors() {
            let hit = monitors.into_iter().find(|m| {
                let p = m.position();
                let s = m.size();
                cursor.x >= f64::from(p.x)
                    && cursor.x < f64::from(p.x + s.width as i32)
                    && cursor.y >= f64::from(p.y)
                    && cursor.y < f64::from(p.y + s.height as i32)
            });
            if hit.is_some() {
                return hit;
            }
        }
    }
    win.primary_monitor()
        .ok()
        .flatten()
        .or_else(|| win.available_monitors().ok().and_then(|m| m.into_iter().next()))
}

fn place_overlay(win: &WebviewWindow, width: f64, height: f64) -> Result<(), String> {
    win.set_size(LogicalSize::new(width, height)).map_err(|e| e.to_string())?;
    let Some(monitor) = target_monitor(win) else {
        return Ok(());
    };
    let scale = monitor.scale_factor();
    let work = *monitor.work_area();
    let w_phys = (width * scale).round() as i32;
    let x = work.position.x + ((work.size.width as i32 - w_phys) / 2).max(0);
    let y = work.position.y + (14.0 * scale).round() as i32;
    win.set_position(PhysicalPosition::new(x, y)).map_err(|e| e.to_string())
}

fn position_toast(win: &WebviewWindow) {
    let _ = win.set_size(LogicalSize::new(TOAST_W, TOAST_H));
    let Some(monitor) = target_monitor(win) else {
        return;
    };
    let scale = monitor.scale_factor();
    let work = *monitor.work_area();
    let w_phys = (TOAST_W * scale).round() as i32;
    let h_phys = (TOAST_H * scale).round() as i32;
    let margin = (16.0 * scale).round() as i32;
    let x = work.position.x + work.size.width as i32 - w_phys - margin;
    let y = work.position.y + work.size.height as i32 - h_phys - margin;
    let _ = win.set_position(PhysicalPosition::new(x, y));
}

/// Applies an overlay mode, honoring the `overlayEnabled` master switch.
fn apply_overlay_mode(app: &AppHandle, state: &AppState, mode: OverlayMode) -> Result<(), String> {
    let cfg = state.engine.config();
    let desired = if cfg.overlay_enabled { mode } else { OverlayMode::Hidden };
    let win = app
        .get_webview_window("overlay")
        .ok_or_else(|| "The HUD overlay window is not available.".to_string())?;

    *state.overlay.mode.lock() = desired;
    // Update the UI layout before showing so the previous mode never flashes.
    let _ = win.emit("overlay-mode", desired);

    match desired {
        OverlayMode::Hidden => {
            let _ = win.set_ignore_cursor_events(true);
            let _ = win.hide();
        }
        OverlayMode::Controls => {
            place_overlay(&win, OVERLAY_W, OVERLAY_H)?;
            win.set_ignore_cursor_events(false).map_err(|e| e.to_string())?;
            win.show().map_err(|e| e.to_string())?;
        }
        OverlayMode::Pill => {
            place_overlay(&win, PILL_W, PILL_H)?;
            let _ = win.set_ignore_cursor_events(true);
            win.show().map_err(|e| e.to_string())?;
        }
    }
    Ok(())
}

/// Alt+9 (default): hidden -> controls, any visible mode -> hidden.
fn handle_overlay_toggle(app: &AppHandle, state: &AppState) {
    let cfg = state.engine.config();
    if !cfg.overlay_enabled {
        log::info!("overlay hotkey ignored: HUD is disabled in settings");
        return;
    }
    let current = *state.overlay.mode.lock();
    let next = if current == OverlayMode::Hidden {
        OverlayMode::Controls
    } else {
        OverlayMode::Hidden
    };
    if let Err(e) = apply_overlay_mode(app, state, next) {
        log::warn!("overlay: {e}");
    }
}

fn show_toast(app: &AppHandle, payload: &ToastPayload) {
    let Some(win) = app.get_webview_window("toast") else {
        return;
    };
    position_toast(&win);
    let _ = win.set_ignore_cursor_events(false);
    let _ = win.emit("toast-show", payload);
    let _ = win.show();
}

fn hide_toast_window(app: &AppHandle) {
    if let Some(win) = app.get_webview_window("toast") {
        let _ = win.hide();
    }
}

fn show_main_window(app: &AppHandle, section: Option<&str>, highlight: Option<&str>) {
    let Some(main) = app.get_webview_window("main") else {
        return;
    };
    let _ = main.unminimize();
    let _ = main.show();
    let _ = main.set_focus();
    if section.is_some() || highlight.is_some() {
        let payload = serde_json::json!({ "section": section, "highlight": highlight });
        let _ = main.emit("navigate", payload);
    }
}

fn emit_save_failed(app: &AppHandle, state: &AppState, error: &str) {
    let _ = app.emit("clip-save-failed", error);
    if state.engine.config().toast_enabled {
        show_toast(app, &ToastPayload::Error { message: error.to_string() });
    }
}

fn shutdown_and_exit(app: &AppHandle, state: &AppState) {
    if state.shutting_down.swap(true, Ordering::SeqCst) {
        return;
    }
    let engine = state.engine.clone();
    let app = app.clone();
    let _ = std::thread::Builder::new().name("or-exit".into()).spawn(move || {
        engine.shutdown();
        app.exit(0);
    });
}

fn install_event_handler(app: &AppHandle, state: &AppState) {
    let app = app.clone();
    let state = state.clone();
    let engine = state.engine.clone();
    engine.set_event_handler(move |event| match event {
        EngineEvent::Status(status) => {
            let _ = app.emit("engine-status", &status);
        }
        EngineEvent::ClipSaved(clip) => {
            let cfg = state.engine.config();
            let _ = app.emit("clip-saved", &clip);
            if cfg.sound_enabled {
                let dir = state.data_dir.clone();
                let _ = std::thread::Builder::new().name("or-chime".into()).spawn(move || {
                    if let Err(e) = winutil::play_clip_chime(&dir) {
                        log::warn!("chime: {e}");
                    }
                });
            }
            if cfg.toast_enabled {
                show_toast(&app, &ToastPayload::Saved { clip });
            }
        }
        EngineEvent::ClipSaveFailed(error) => emit_save_failed(&app, &state, &error),
        EngineEvent::OverlayToggle => handle_overlay_toggle(&app, &state),
    });
}

fn setup_tray(app: &tauri::App) -> tauri::Result<()> {
    let show = MenuItem::with_id(app, "show", "Open OpenReplay", true, None::<&str>)?;
    let save = MenuItem::with_id(app, "save", "Save Clip Now", true, None::<&str>)?;
    let clips_item = MenuItem::with_id(app, "clips", "Open Clips Folder", true, None::<&str>)?;
    let sep = PredefinedMenuItem::separator(app)?;
    let quit = MenuItem::with_id(app, "quit", "Quit OpenReplay", true, None::<&str>)?;
    let menu = Menu::with_items(app, &[&show, &save, &clips_item, &sep, &quit])?;

    let mut builder = TrayIconBuilder::with_id("openreplay-tray")
        .menu(&menu)
        .tooltip("OpenReplay — replay buffer")
        .show_menu_on_left_click(false);
    if let Some(icon) = app.default_window_icon().cloned() {
        builder = builder.icon(icon);
    }
    builder
        .on_menu_event(|app, event| {
            let state = app.state::<AppState>().inner().clone();
            match event.id.as_ref() {
                "show" => show_main_window(app, None, None),
                "save" => {
                    if let Err(error) = state.engine.save_clip(None) {
                        emit_save_failed(app, &state, &error);
                    }
                }
                "clips" => {
                    let dir = PathBuf::from(state.engine.config().output_dir);
                    if let Err(e) = std::fs::create_dir_all(&dir) {
                        log::warn!("open clips folder: {e}");
                    }
                    if let Err(e) = clips::open_with_default_app(&dir) {
                        log::warn!("open clips folder: {e}");
                    }
                }
                "quit" => shutdown_and_exit(app, &state),
                _ => {}
            }
        })
        .on_tray_icon_event(|tray, event| {
            if let TrayIconEvent::Click {
                button: MouseButton::Left,
                button_state: MouseButtonState::Up,
                ..
            } = event
            {
                show_main_window(tray.app_handle(), None, None);
            }
        })
        .build(app)?;
    Ok(())
}

// ---------------------------------------------------------------------------
// Commands
// ---------------------------------------------------------------------------

async fn run_blocking<T, F>(f: F) -> Result<T, String>
where
    T: Send + 'static,
    F: FnOnce() -> T + Send + 'static,
{
    tauri::async_runtime::spawn_blocking(f)
        .await
        .map_err(|e| format!("Background task failed: {e}"))
}

#[tauri::command]
fn get_config(state: State<'_, AppState>) -> AppConfig {
    state.engine.config()
}

#[tauri::command]
async fn update_config(app: AppHandle, state: State<'_, AppState>, config: AppConfig) -> Result<AppConfig, String> {
    let state = state.inner().clone();
    let engine = state.engine.clone();
    let result = run_blocking(move || engine.update_config(config)).await?;
    let applied = state.engine.config();
    let _ = app.emit("config-changed", &applied);
    if !applied.overlay_enabled {
        let _ = apply_overlay_mode(&app, &state, OverlayMode::Hidden);
    }
    result
}

#[tauri::command]
fn get_status(state: State<'_, AppState>) -> EngineStatus {
    state.engine.status()
}

#[tauri::command]
async fn start_engine(state: State<'_, AppState>) -> Result<(), String> {
    let engine = state.engine.clone();
    run_blocking(move || engine.start()).await
}

#[tauri::command]
async fn stop_engine(state: State<'_, AppState>) -> Result<(), String> {
    let engine = state.engine.clone();
    run_blocking(move || engine.stop()).await
}

#[tauri::command]
async fn restart_engine(state: State<'_, AppState>) -> Result<(), String> {
    let engine = state.engine.clone();
    run_blocking(move || engine.restart()).await
}

#[tauri::command]
fn save_clip(state: State<'_, AppState>, duration_ms: Option<u64>) -> Result<(), String> {
    state.engine.save_clip(duration_ms)
}

#[tauri::command]
async fn list_clips(state: State<'_, AppState>) -> Result<Vec<ClipMeta>, String> {
    let engine = state.engine.clone();
    run_blocking(move || {
        let dir = PathBuf::from(engine.config().output_dir);
        clips::list_clips(&dir)
    })
    .await
}

#[tauri::command]
async fn trim_clip(path: String, start_ms: u64, end_ms: u64) -> Result<ClipMeta, String> {
    run_blocking(move || {
        let input = PathBuf::from(&path);
        if !clips::is_clip_file(&input) {
            return Err("That file is not a clip in the gallery.".to_string());
        }
        let output = clips::trim_output_path(&input, start_ms, end_ms);
        clips::trim_clip(&input, &output, start_ms, end_ms)
    })
    .await?
}

#[tauri::command]
async fn delete_clip(path: String) -> Result<(), String> {
    run_blocking(move || clips::delete_clip(&PathBuf::from(path))).await?
}

#[tauri::command]
async fn copy_clip(path: String) -> Result<(), String> {
    run_blocking(move || clips::copy_file_to_clipboard(&PathBuf::from(path))).await?
}

#[tauri::command]
async fn reveal_clip(path: String) -> Result<(), String> {
    run_blocking(move || clips::reveal_in_explorer(&PathBuf::from(path))).await?
}

#[tauri::command]
async fn open_clip(path: String) -> Result<(), String> {
    run_blocking(move || clips::open_with_default_app(&PathBuf::from(path))).await?
}

#[tauri::command]
async fn open_output_folder(state: State<'_, AppState>) -> Result<(), String> {
    let dir = PathBuf::from(state.engine.config().output_dir);
    run_blocking(move || {
        std::fs::create_dir_all(&dir).map_err(|e| format!("Couldn't create the clips folder: {e}"))?;
        clips::open_with_default_app(&dir)
    })
    .await?
}

#[tauri::command]
async fn list_monitors() -> Vec<MonitorInfo> {
    run_blocking(capture::list_monitors).await.unwrap_or_default()
}

#[tauri::command]
async fn list_microphones() -> Vec<AudioDeviceInfo> {
    run_blocking(audio::list_microphones).await.unwrap_or_default()
}

#[tauri::command]
fn overlay_set_mode(app: AppHandle, state: State<'_, AppState>, mode: OverlayMode) -> Result<(), String> {
    apply_overlay_mode(&app, &state, mode)
}

#[tauri::command]
fn overlay_get_mode(state: State<'_, AppState>) -> OverlayMode {
    *state.overlay.mode.lock()
}

#[tauri::command]
fn hide_toast(app: AppHandle) {
    hide_toast_window(&app);
}

#[tauri::command]
fn open_main(app: AppHandle, section: Option<String>, highlight: Option<String>) {
    hide_toast_window(&app);
    show_main_window(&app, section.as_deref(), highlight.as_deref());
}

#[tauri::command]
fn test_sound(state: State<'_, AppState>) -> Result<(), String> {
    winutil::play_clip_chime(&state.data_dir)
}

#[tauri::command]
async fn get_app_info(state: State<'_, AppState>) -> Result<AppInfo, String> {
    let data_dir = state.data_dir.clone();
    run_blocking(move || {
        let ffmpeg = ffmpeg::locate_ffmpeg().ok();
        let version = ffmpeg.as_ref().and_then(|p| ffmpeg::ffmpeg_version(p));
        AppInfo {
            version: env!("CARGO_PKG_VERSION").to_string(),
            ffmpeg_path: ffmpeg.map(|p| p.to_string_lossy().to_string()),
            ffmpeg_version: version,
            config_path: config::config_path().to_string_lossy().to_string(),
            data_dir: data_dir.to_string_lossy().to_string(),
        }
    })
    .await
}

#[tauri::command]
fn quit_app(app: AppHandle, state: State<'_, AppState>) {
    let state = state.inner().clone();
    shutdown_and_exit(&app, &state);
}

// ---------------------------------------------------------------------------
// Entry point
// ---------------------------------------------------------------------------

/// Builds and runs the Tauri application.
pub fn run() {
    logger::init();

    let app = tauri::Builder::default()
        .plugin(tauri_plugin_dialog::init())
        .invoke_handler(tauri::generate_handler![
            get_config,
            update_config,
            get_status,
            start_engine,
            stop_engine,
            restart_engine,
            save_clip,
            list_clips,
            trim_clip,
            delete_clip,
            copy_clip,
            reveal_clip,
            open_clip,
            open_output_folder,
            list_monitors,
            list_microphones,
            overlay_set_mode,
            overlay_get_mode,
            hide_toast,
            open_main,
            test_sound,
            get_app_info,
            quit_app,
        ])
        .setup(|app| {
            let (cfg, cfg_warning) = config::load_config();
            if let Some(warning) = cfg_warning {
                log::warn!("{warning}");
            }

            let data_dir = app
                .path()
                .app_data_dir()
                .unwrap_or_else(|_| std::env::temp_dir().join("OpenReplay"));
            let _ = std::fs::create_dir_all(&data_dir);

            let engine = Arc::new(Engine::new(cfg.clone()));
            let state = AppState {
                engine: engine.clone(),
                overlay: Arc::new(OverlayController::default()),
                data_dir,
                shutting_down: Arc::new(AtomicBool::new(false)),
            };
            app.manage(state.clone());

            install_event_handler(app.handle(), &state);

            // Helper windows: click-through & hidden from screen capture.
            for label in ["overlay", "toast"] {
                if let Some(win) = app.get_webview_window(label) {
                    let _ = win.set_ignore_cursor_events(true);
                    let _ = win.hide();
                    match win.hwnd() {
                        Ok(hwnd) => {
                            let raw = hwnd.0 as isize;
                            if let Err(e) = winutil::exclude_window_from_capture(raw) {
                                log::warn!("could not exclude {label} from capture: {e}");
                            }
                            if let Err(e) = winutil::make_window_no_activate(raw) {
                                log::warn!("could not set no-activate on {label}: {e}");
                            }
                        }
                        Err(e) => log::warn!("no HWND for {label}: {e}"),
                    }
                }
            }

            setup_tray(app)?;

            // Close-to-tray for the main window; closing quits when disabled.
            if let Some(main) = app.get_webview_window("main") {
                let handle = app.handle().clone();
                let close_state = state.clone();
                main.on_window_event(move |event| {
                    if let tauri::WindowEvent::CloseRequested { api, .. } = event {
                        api.prevent_close();
                        if close_state.shutting_down.load(Ordering::SeqCst) {
                            return;
                        }
                        let cfg = close_state.engine.config();
                        if cfg.minimize_to_tray_on_close {
                            if let Some(w) = handle.get_webview_window("main") {
                                let _ = w.hide();
                            }
                        } else {
                            shutdown_and_exit(&handle, &close_state);
                        }
                    }
                });
            }

            engine.register_hotkeys();
            if cfg.auto_start {
                engine.start();
            }
            log::info!("OpenReplay ready (autoStart={})", cfg.auto_start);
            Ok(())
        })
        .build(tauri::generate_context!())
        .expect("failed to build OpenReplay");

    app.run(|app_handle, event| {
        if let RunEvent::Exit = event {
            if let Some(state) = app_handle.try_state::<AppState>() {
                state.engine.shutdown();
            }
        }
    });
}

//! Global hotkeys via Win32 `RegisterHotKey`.
//!
//! Unlike low-level keyboard hooks, `RegisterHotKey` is delivered by the
//! system's raw input path, so it keeps working when a game or video player
//! runs in exclusive fullscreen on another thread's message queue. The hotkey
//! thread owns a message loop; bindings are plain strings such as `Alt+0`,
//! `Ctrl+Shift+F9` or `Alt+9`.

use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::mpsc::SyncSender;
use std::thread::JoinHandle;

use windows::Win32::Foundation::{LPARAM, WPARAM};
use windows::Win32::UI::Input::KeyboardAndMouse::{
    HOT_KEY_MODIFIERS, MOD_ALT, MOD_CONTROL, MOD_NOREPEAT, MOD_SHIFT, MOD_WIN, RegisterHotKey,
    UnregisterHotKey,
};
use windows::Win32::UI::WindowsAndMessaging::{GetMessageW, MSG, PostThreadMessageW, WM_HOTKEY, WM_QUIT};

/// Logical actions that can be bound to a hotkey.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum HotkeyAction {
    SaveClip,
    ToggleOverlay,
}

impl HotkeyAction {
    #[must_use]
    pub const fn label(self) -> &'static str {
        match self {
            Self::SaveClip => "Save clip",
            Self::ToggleOverlay => "Toggle HUD overlay",
        }
    }

    #[must_use]
    pub const fn id(self) -> i32 {
        match self {
            Self::SaveClip => 0x51,
            Self::ToggleOverlay => 0x52,
        }
    }
}

/// Parsed hotkey: Win32 modifier flags (without `MOD_NOREPEAT`) and a virtual-key code.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct HotkeySpec {
    pub modifiers: u32,
    pub vk: u32,
}

impl HotkeySpec {
    /// Win32 modifier flags including `MOD_NOREPEAT`.
    #[must_use]
    pub fn win32_modifiers(&self) -> HOT_KEY_MODIFIERS {
        HOT_KEY_MODIFIERS((self.modifiers | MOD_NOREPEAT.0) & 0xffff)
    }

    /// Canonical display form, e.g. `Ctrl+Alt+F9`.
    #[must_use]
    pub fn canonical(&self) -> String {
        let mut parts: Vec<&str> = Vec::new();
        if self.modifiers & MOD_CONTROL.0 != 0 {
            parts.push("Ctrl");
        }
        if self.modifiers & MOD_ALT.0 != 0 {
            parts.push("Alt");
        }
        if self.modifiers & MOD_SHIFT.0 != 0 {
            parts.push("Shift");
        }
        if self.modifiers & MOD_WIN.0 != 0 {
            parts.push("Win");
        }
        parts.push(vk_name(self.vk));
        parts.join("+")
    }

    /// Whether this is a function key (which may be used without modifiers).
    #[must_use]
    pub fn is_function_key(&self) -> bool {
        (0x70..=0x87).contains(&self.vk)
    }
}

fn vk_name(vk: u32) -> &'static str {
    match vk {
        0x30..=0x39 => ["0", "1", "2", "3", "4", "5", "6", "7", "8", "9"][(vk - 0x30) as usize],
        0x41..=0x5A => [
            "A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K", "L", "M", "N", "O", "P", "Q", "R", "S", "T",
            "U", "V", "W", "X", "Y", "Z",
        ][(vk - 0x41) as usize],
        0x70..=0x87 => [
            "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12", "F13", "F14", "F15", "F16",
            "F17", "F18", "F19", "F20", "F21", "F22", "F23", "F24",
        ][(vk - 0x70) as usize],
        0x20 => "Space",
        0x09 => "Tab",
        0x0D => "Enter",
        0x1B => "Esc",
        0x08 => "Backspace",
        0x2D => "Insert",
        0x2E => "Delete",
        0x24 => "Home",
        0x23 => "End",
        0x21 => "PageUp",
        0x22 => "PageDown",
        0x26 => "Up",
        0x28 => "Down",
        0x25 => "Left",
        0x27 => "Right",
        0x2C => "PrintScreen",
        0x13 => "Pause",
        0x91 => "ScrollLock",
        0x2A => "Num*",
        0x6A => "Num*",
        0x6B => "Num+",
        0x6D => "Num-",
        0x6E => "Num.",
        0x6F => "Num/",
        0x60..=0x69 => ["Num0", "Num1", "Num2", "Num3", "Num4", "Num5", "Num6", "Num7", "Num8", "Num9"]
            [(vk - 0x60) as usize],
        _ => "Key",
    }
}

fn parse_key(token: &str) -> Result<u32, String> {
    let t = token.trim();
    let lower = t.to_ascii_lowercase();
    if lower.chars().count() == 1 {
        let c = lower.chars().next().unwrap_or(' ');
        if c.is_ascii_alphabetic() {
            return Ok(0x41 + u32::from(c as u8 - b'a'));
        }
        if c.is_ascii_digit() {
            return Ok(0x30 + u32::from(c as u8 - b'0'));
        }
    }
    if let Some(rest) = lower.strip_prefix('f') {
        if let Ok(n) = rest.parse::<u32>() {
            if (1..=24).contains(&n) {
                return Ok(0x70 + n - 1);
            }
            return Err(format!("Function key F{n} is out of range (F1–F24)."));
        }
    }
    let vk = match lower.as_str() {
        "space" | "spacebar" => 0x20,
        "tab" => 0x09,
        "enter" | "return" => 0x0D,
        "esc" | "escape" => 0x1B,
        "backspace" => 0x08,
        "insert" | "ins" => 0x2D,
        "delete" | "del" => 0x2E,
        "home" => 0x24,
        "end" => 0x23,
        "pageup" | "pgup" => 0x21,
        "pagedown" | "pgdn" => 0x22,
        "up" | "arrowup" => 0x26,
        "down" | "arrowdown" => 0x28,
        "left" | "arrowleft" => 0x25,
        "right" | "arrowright" => 0x27,
        "printscreen" | "prtsc" | "snapshot" => 0x2C,
        "pause" => 0x13,
        "scrolllock" => 0x91,
        "num*" | "multiply" => 0x6A,
        "num+" | "add" => 0x6B,
        "num-" | "subtract" => 0x6D,
        "num." | "decimal" => 0x6E,
        "num/" | "divide" => 0x6F,
        "num0" | "numpad0" => 0x60,
        "num1" | "numpad1" => 0x61,
        "num2" | "numpad2" => 0x62,
        "num3" | "numpad3" => 0x63,
        "num4" | "numpad4" => 0x64,
        "num5" | "numpad5" => 0x65,
        "num6" | "numpad6" => 0x66,
        "num7" | "numpad7" => 0x67,
        "num8" | "numpad8" => 0x68,
        "num9" | "numpad9" => 0x69,
        _ => return Err(format!("Unknown key \"{t}\".")),
    };
    Ok(vk)
}

/// Parses a hotkey string like `Alt+0`, `Ctrl+Shift+F10`, `Win+Alt+Space`.
pub fn parse_hotkey(input: &str) -> Result<HotkeySpec, String> {
    let trimmed = input.trim();
    if trimmed.is_empty() {
        return Err("Hotkey is empty.".into());
    }
    let tokens: Vec<&str> = trimmed.split('+').map(str::trim).filter(|s| !s.is_empty()).collect();
    if tokens.is_empty() {
        return Err("Hotkey is empty.".into());
    }
    let key_token = tokens[tokens.len() - 1];
    let mut modifiers = 0u32;
    for token in &tokens[..tokens.len() - 1] {
        let bit = match token.to_ascii_lowercase().as_str() {
            "alt" | "option" => MOD_ALT.0,
            "ctrl" | "control" => MOD_CONTROL.0,
            "shift" => MOD_SHIFT.0,
            "win" | "windows" | "super" | "meta" | "cmd" => MOD_WIN.0,
            other => return Err(format!("Unknown modifier \"{other}\". Use Ctrl, Alt, Shift or Win.")),
        };
        if modifiers & bit != 0 {
            return Err(format!("Modifier \"{token}\" is listed twice."));
        }
        modifiers |= bit;
    }
    let vk = parse_key(key_token)?;
    let spec = HotkeySpec { modifiers, vk };
    if modifiers == 0 && !spec.is_function_key() {
        return Err("Add at least one modifier (Ctrl, Alt, Shift or Win), or use F1–F24.".into());
    }
    Ok(spec)
}

/// A hotkey binding to register.
#[derive(Debug, Clone)]
pub struct HotkeyBinding {
    pub action: HotkeyAction,
    pub hotkey: String,
}

/// Result of registering a set of hotkeys.
#[derive(Debug, Clone, Default)]
pub struct HotkeyRegistration {
    pub registered: Vec<(HotkeyAction, String)>,
    pub errors: Vec<String>,
}

/// Handle to the hotkey message-loop thread. Dropping it unregisters all
/// hotkeys and joins the thread.
pub struct HotkeyManager {
    thread_id: AtomicU32,
    join: Option<JoinHandle<()>>,
}

impl HotkeyManager {
    /// Registers the given bindings on a fresh thread. `on_hotkey` is invoked
    /// from the hotkey thread and should return quickly (e.g. enqueue work).
    /// Drop or call [`HotkeyManager::stop`] to unregister and join the thread.
    pub fn start_manager<F>(bindings: Vec<HotkeyBinding>, on_hotkey: F) -> (HotkeyManager, HotkeyRegistration)
    where
        F: Fn(HotkeyAction) + Send + 'static,
    {
        let (ready_tx, ready_rx) = std::sync::mpsc::sync_channel::<HotkeyRegistration>(1);
        let (tid_tx, tid_rx) = std::sync::mpsc::sync_channel::<u32>(1);
        let join = std::thread::Builder::new()
            .name("or-hotkeys".into())
            .spawn(move || hotkey_thread(bindings, on_hotkey, ready_tx, tid_tx))
            .ok();
        let reg = ready_rx.recv().unwrap_or_default();
        let thread_id = tid_rx.recv().unwrap_or(0);
        (
            Self { thread_id: AtomicU32::new(thread_id), join },
            reg,
        )
    }

    /// Unregisters all hotkeys and joins the message-loop thread.
    pub fn stop(&mut self) {
        let tid = self.thread_id.swap(0, Ordering::SeqCst);
        if tid != 0 {
            unsafe {
                let _ = PostThreadMessageW(tid, WM_QUIT, WPARAM(0), LPARAM(0));
            }
        }
        if let Some(join) = self.join.take() {
            let _ = join.join();
        }
    }
}

impl Drop for HotkeyManager {
    fn drop(&mut self) {
        self.stop();
    }
}

fn hotkey_thread<F>(
    bindings: Vec<HotkeyBinding>,
    on_hotkey: F,
    ready_tx: SyncSender<HotkeyRegistration>,
    tid_tx: SyncSender<u32>,
) where
    F: Fn(HotkeyAction),
{
    unsafe {
        let tid = windows::Win32::System::Threading::GetCurrentThreadId();
        let _ = tid_tx.send(tid);
    }
    let mut registration = HotkeyRegistration::default();
    let mut actions: Vec<(i32, HotkeyAction)> = Vec::new();

    for binding in bindings {
        match parse_hotkey(&binding.hotkey) {
            Ok(spec) => {
                let id = binding.action.id();
                let ok = unsafe {
                    RegisterHotKey(None, id, spec.win32_modifiers(), spec.vk).is_ok()
                };
                if ok {
                    actions.push((id, binding.action));
                    registration.registered.push((binding.action, spec.canonical()));
                } else {
                    registration.errors.push(format!(
                        "Couldn't register {} for {} — another app may already use it.",
                        spec.canonical(),
                        binding.action.label().to_ascii_lowercase()
                    ));
                }
            }
            Err(e) => registration
                .errors
                .push(format!("Invalid hotkey \"{}\" for {}: {e}", binding.hotkey, binding.action.label().to_ascii_lowercase())),
        }
    }
    let _ = ready_tx.send(registration);

    if actions.is_empty() {
        return;
    }

    unsafe {
        let mut msg = MSG::default();
        loop {
            let ret = GetMessageW(&mut msg, None, 0, 0);
            if ret.0 <= 0 {
                break;
            }
            if msg.message == WM_HOTKEY {
                let id = msg.wParam.0 as i32;
                if let Some((_, action)) = actions.iter().find(|(a, _)| *a == id) {
                    on_hotkey(*action);
                }
            }
        }
        for (id, _) in &actions {
            let _ = UnregisterHotKey(None, *id);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_common_hotkeys() {
        let c = parse_hotkey("Alt+0").unwrap();
        assert_eq!(c.modifiers, MOD_ALT.0);
        assert_eq!(c.vk, 0x30);
        assert_eq!(c.canonical(), "Alt+0");

        let n = parse_hotkey("alt+9").unwrap();
        assert_eq!(n.modifiers, MOD_ALT.0);
        assert_eq!(n.vk, 0x39);
        assert_eq!(n.canonical(), "Alt+9");

        let f = parse_hotkey("Ctrl + Shift + F10").unwrap();
        assert_eq!(f.modifiers, MOD_CONTROL.0 | MOD_SHIFT.0);
        assert_eq!(f.vk, 0x79);
        assert_eq!(f.canonical(), "Ctrl+Shift+F10");

        let digits = parse_hotkey("Win+Alt+7").unwrap();
        assert_eq!(digits.modifiers, MOD_WIN.0 | MOD_ALT.0);
        assert_eq!(digits.vk, 0x37);
        assert_eq!(digits.canonical(), "Alt+Win+7");

        let f9 = parse_hotkey("F9").unwrap();
        assert_eq!(f9.modifiers, 0);
        assert_eq!(f9.vk, 0x78);

        let space = parse_hotkey("Ctrl+Space").unwrap();
        assert_eq!(space.vk, 0x20);
        assert_eq!(space.canonical(), "Ctrl+Space");
    }

    #[test]
    fn rejects_invalid_hotkeys() {
        assert!(parse_hotkey("").is_err());
        assert!(parse_hotkey("C").is_err()); // needs a modifier
        assert!(parse_hotkey("Alt+").is_err());
        assert!(parse_hotkey("Alt+Alt+C").is_err());
        assert!(parse_hotkey("Hyper+C").is_err());
        assert!(parse_hotkey("Alt+F25").is_err());
        assert!(parse_hotkey("Alt+€").is_err());
    }

    #[test]
    fn mod_norepeat_is_set() {
        let spec = parse_hotkey("Alt+0").unwrap();
        let mods = spec.win32_modifiers();
        assert_eq!(mods.0 & MOD_NOREPEAT.0, MOD_NOREPEAT.0);
        assert_eq!(mods.0 & 0xffff, MOD_ALT.0 | MOD_NOREPEAT.0);
    }

    #[test]
    fn registration_can_be_started_and_stopped() {
        // Use a rare combination to avoid colliding with real user hotkeys.
        let (mut manager, reg) = HotkeyManager::start_manager(
            vec![
                HotkeyBinding { action: HotkeyAction::SaveClip, hotkey: "Ctrl+Alt+Shift+F23".into() },
                HotkeyBinding { action: HotkeyAction::ToggleOverlay, hotkey: "Ctrl+Alt+Shift+F22".into() },
            ],
            |_| {},
        );
        assert_eq!(reg.registered.len(), 2, "errors: {:?}", reg.errors);
        assert!(reg.errors.is_empty());
        manager.stop();
    }

    #[test]
    fn double_registration_reports_conflict() {
        let bindings = vec![HotkeyBinding { action: HotkeyAction::SaveClip, hotkey: "Ctrl+Alt+Shift+F21".into() }];
        let (manager, first) = HotkeyManager::start_manager(bindings.clone(), |_| {});
        assert_eq!(first.registered.len(), 1, "errors: {:?}", first.errors);
        let (manager2, second) = HotkeyManager::start_manager(bindings, |_| {});
        assert_eq!(second.registered.len(), 0);
        assert_eq!(second.errors.len(), 1);
        assert!(second.errors[0].contains("Ctrl+Alt+Shift+F21"));
        drop(manager2);
        drop(manager);
    }
}

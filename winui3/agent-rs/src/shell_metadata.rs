//! Inspect only the shell item under the pointer. No UIA Invoke, Resolve,
//! text pattern, clipboard, process launch or persistent UI metadata.
use super::{windows_dir, Expect, Kind, Nav};
use std::{os::windows::fs::MetadataExt, path::PathBuf};
use windows::{
    core::{Interface, PCWSTR},
    Win32::{
        Foundation::{HANDLE, POINT},
        System::Com::*,
        UI::{Accessibility::*, Shell::*},
    },
};
struct Apartment;
impl Drop for Apartment {
    fn drop(&mut self) {
        unsafe { CoUninitialize() }
    }
}
// Inspect only accessibility state and ancestry; never read Value, Name or document text.
pub(super) fn accessible_focus(root:isize, focus:isize, pid:u32, receiver:u32, text:bool) -> Option<()> {
    unsafe {
        CoInitializeEx(None, COINIT_MULTITHREADED).ok().ok()?;
        let _apartment=Apartment;
        let ui:IUIAutomation2=CoCreateInstance(&CUIAutomation8,None,CLSCTX_INPROC_SERVER).ok()?;
        ui.SetConnectionTimeout(180).ok()?;
        ui.SetTransactionTimeout(120).ok()?;
        let el=ui.GetFocusedElement().ok()?;
        let process=el.CurrentProcessId().ok()? as u32;
        if (process!=pid && process!=receiver) || !el.CurrentHasKeyboardFocus().ok()?.as_bool() ||
            el.CurrentIsPassword().ok()?.as_bool() || !el.CurrentIsEnabled().ok()?.as_bool() || el.CurrentIsOffscreen().ok()?.as_bool() {return None;}
        if text {
            let value:IUIAutomationValuePattern=el.GetCurrentPatternAs(UIA_ValuePatternId).ok()?;
            if value.CurrentIsReadOnly().ok()?.as_bool() {return None;}
        }
        let walker=ui.RawViewWalker().ok()?;
        let mut node=el.clone();
        for _ in 0..64 {
            let hwnd=node.CurrentNativeWindowHandle().ok()?.0 as isize;
            if hwnd==focus || hwnd==root {
                return ui.CompareElements(&el,&ui.GetFocusedElement().ok()?).ok()?.as_bool().then_some(());
            }
            node=walker.GetParentElement(&node).ok()?;
        }
        None
    }
}
fn normal_item(name: &str) -> bool {
    !name.is_empty()
        && name.len() <= 240
        && !name.ends_with(['.', ' '])
        && !name.contains(['/', '\\', ':', '\0'])
        && !name.chars().any(char::is_control)
}
fn launch_id(raw: &str) -> Option<Expect> {
    let id = raw.trim().to_ascii_lowercase();
    let id = id
        .strip_prefix("appid: ")
        .or_else(|| id.strip_prefix("appid:"))
        .unwrap_or(&id);
    if matches!(
        id,
        "microsoft.windows.explorer"
            | "microsoft.windows.fileexplorer"
            | "microsoft.windows.explorer!app"
    ) {
        return Some(Expect::Files);
    }
    if id == "microsoft.windowsnotepad_8wekyb3d8bbwe!app" || id == "microsoft.windows.notepad" {
        return Some(Expect::Program("notepad".into()));
    }
    let (family, app) = id.split_once('!')?;
    if !matches!(
        family,
        "microsoft.windowscalculator_8wekyb3d8bbwe"
            | "microsoft.paint_8wekyb3d8bbwe"
            | "microsoft.windows.photos_8wekyb3d8bbwe"
            | "microsoft.windowsnotepad_8wekyb3d8bbwe"
    ) || app.is_empty()
        || !app.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'.')
    {
        return None;
    }
    Some(Expect::Program(id.into()))
}
fn desktop_item(name: &str, live: bool) -> Option<Expect> {
    if !normal_item(name) {
        return None;
    }
    let mut found = None;
    for id in [FOLDERID_Desktop, FOLDERID_PublicDesktop] {
        let p =
            unsafe { SHGetKnownFolderPath(&id, KF_FLAG_DONT_VERIFY, HANDLE::default()) }.ok()?;
        let path = unsafe { p.to_string() };
        unsafe { CoTaskMemFree(Some(p.0.cast())) };
        let dir = PathBuf::from(path.ok()?);
        if !dir.is_absolute()
            || dir.to_string_lossy().starts_with(r"\\")
            || dir.metadata().ok()?.file_attributes() & 0x400 != 0
        {
            return None;
        }
        for entry in std::fs::read_dir(&dir).ok()? {
            let file = entry.ok()?;
            let leaf = file.file_name().into_string().ok()?;
            if !leaf.eq_ignore_ascii_case(name)
                && !leaf.eq_ignore_ascii_case(&format!("{name}.lnk"))
            {
                continue;
            }
            let attr = file.metadata().ok()?;
            if attr.file_attributes() & 0x400 != 0 || found.is_some() {
                return None;
            }
            if attr.is_dir() {
                found = Some(Expect::Files);
                continue;
            }
            if !leaf.to_ascii_lowercase().ends_with(".lnk") || attr.len() > 65536 {
                return None;
            }
            let link: IShellLinkW =
                unsafe { CoCreateInstance(&ShellLink, None, CLSCTX_INPROC_SERVER) }.ok()?;
            let store: IPersistFile = link.cast().ok()?;
            let full: Vec<u16> = file.path().to_str()?.encode_utf16().chain([0]).collect();
            let mut args = [0u16; 2048];
            let mut target = [0u16; 2048];
            unsafe {
                store.Load(PCWSTR(full.as_ptr()), STGM_READ).ok()?;
                link.GetArguments(&mut args).ok()?;
                link.GetPath(&mut target, std::ptr::null_mut(), SLGP_RAWPATH.0 as u32)
                    .ok()?;
            }
            if args[0] != 0 {
                return None;
            }
            let target = String::from_utf16(&target[..target.iter().position(|c| *c == 0)?])
                .ok()?
                .to_ascii_lowercase();
            let win = windows_dir()?;
            if target == format!(r"{win}\system32\notepad.exe")
                || target == format!(r"{win}\notepad.exe")
            {
                found = Some(Expect::Program("notepad".into()));
            } else if target == format!(r"{win}\explorer.exe") {
                found = Some(Expect::Files);
            } else if live && target.ends_with(".exe") && target.as_bytes().get(1)==Some(&b':') &&
                !target.contains('%') && PathBuf::from(&target).is_file() && ordinary_app(target.rsplit('\\').next()?) {
                found=Some(Expect::Program(target));
            } else {
                return None;
            }
        }
    }
    found
}
fn folder(t: &str) -> bool {
    matches!(
        t.trim().to_ascii_lowercase().as_str(),
        "file folder" | "folder" | "文件夹" | "資料夾"
    )
}
fn ordinary_app(id:&str) -> bool {
    let lower=id.to_ascii_lowercase();
    !["cmd", "powershell", "pwsh", "terminal", "wscript", "cscript", "mshta", "regedit", "taskmgr", "rundll32", "runas", "credential", "password", "powershell_ise", "admin", "securityhealth", "controlpanel", "shutdown", "logoff", "systemsettings", "命令提示符", "管理员", "终端", "运行命令", "注册表", "密码", "关机", "重启"]
        .iter().any(|word|lower.contains(word)) && super::super::gpu::shell_app_allowed(&lower)
}
pub(super) fn search_name(text:&str) -> bool {
    !text.trim().is_empty() && ordinary_app(text) && text.chars().all(|c| c.is_alphanumeric() || matches!(c, ' ' | '-' | '_' | '+' | '·'))
}
fn verified_app(id:&str) -> Option<Expect> {
    let id=id.strip_prefix("AppListItem_").or_else(||id.strip_prefix("Appid: ")).unwrap_or(id);
    let (family,app)=id.split_once('!')?;
    let (_,publisher)=family.rsplit_once('_')?;
    if publisher.len()!=13 || !publisher.bytes().all(|c|c.is_ascii_alphanumeric()) || app.is_empty() ||
        !id.bytes().all(|c|c.is_ascii_alphanumeric() || matches!(c,b'.'|b'-'|b'_'|b'!')) || !ordinary_app(id) {return None;}
    Some(Expect::Program(id.to_ascii_lowercase()))
}
pub(super) fn local_query(text: &str) -> bool {
    matches!(
        text.to_ascii_lowercase().as_str(),
        "记事本"
            | "記事本"
            | "notepad"
            | "计算器"
            | "計算機"
            | "calculator"
            | "画图"
            | "小畫家"
            | "paint"
            | "文件资源管理器"
            | "file explorer"
    )
}
fn search_edit(id: &str, class: &str) -> bool {
    matches!(
        id,
        "SearchBox"
            | "SearchTextBox"
            | "SearchBoxTextBox"
            | "SearchInput"
            | "SearchBoxInput"
            | "SearchEditBox"
    ) && matches!(
        class,
        "TextBox" | "RichEditBox" | "Edit" | "RichEditD2DPT" | "SearchBox" | "AutoSuggestBox"
    )
}
fn result_id(id: &str, class: &str) -> Option<Expect> {
    if let Some(e) = launch_id(id) {
        return Some(e);
    }
    if matches!(
        class,
        "StartMenuPinnedListItem"
            | "StartMenuAppListItem"
            | "StartMenuAppListItemAutomationPeer"
            | "StartMenuPinnedListItemAutomationPeer"
            | "GridViewItem"
            | "ListViewItem"
    ) {
        let item = id.strip_prefix("AppListItem_").and_then(launch_id)?;
        if item == Expect::Program("notepad".into()) {
            return Some(item);
        }
    }
    None
}
pub(super) fn focus(
    kind: Kind,
    pid: u32,
    action: Nav,
    live: bool,
) -> Option<((String, String), Option<Expect>)> {
    if !matches!(kind, Kind::Start | Kind::Search) {
        return None;
    }
    unsafe {
        CoInitializeEx(None, COINIT_MULTITHREADED).ok().ok()?;
        let _apartment = Apartment;
        let ui: IUIAutomation2 =
            CoCreateInstance(&CUIAutomation8, None, CLSCTX_INPROC_SERVER).ok()?;
        ui.SetConnectionTimeout(180).ok()?;
        ui.SetTransactionTimeout(120).ok()?;
        let el = ui.GetFocusedElement().ok()?;
        if el.CurrentProcessId().ok()? != pid as i32
            || !el.CurrentHasKeyboardFocus().ok()?.as_bool()
            || el.CurrentIsPassword().ok()?.as_bool()
            || !el.CurrentIsEnabled().ok()?.as_bool()
            || el.CurrentIsOffscreen().ok()?.as_bool()
        {
            return None;
        }
        let id = el.CurrentAutomationId().ok()?.to_string();
        let class = el.CurrentClassName().ok()?.to_string();
        let ty = el.CurrentControlType().ok()?;
        let edit = (kind == Kind::Search || live && kind == Kind::Start) && ty == UIA_EditControlTypeId && (live || search_edit(&id, &class));
        let result = if ty == UIA_ListItemControlTypeId || ty == UIA_ButtonControlTypeId {
            result_id(&id, &class).or_else(|| if live {verified_app(&id)} else {None})
        } else {
            None
        };
        let valid = match action {
            Nav::Query | Nav::Erase => edit,
            Nav::Result => result.is_some(),
            Nav::Arrow | Nav::Tab => edit || result.is_some(),
            Nav::Escape => true,
            _ => false,
        };
        valid.then_some(((id, class), result))
    }
}
pub(super) fn destination(
    kind: Kind,
    pid: u32,
    [x, y]: [i32; 2],
    count: u32,
    live: bool,
) -> Option<Option<Expect>> {
    if count == 0 || !live && count > 2 {
        return None;
    }
    unsafe {
        CoInitializeEx(None, COINIT_MULTITHREADED).ok().ok()?;
        let _apartment = Apartment;
        let ui: IUIAutomation2 =
            CoCreateInstance(&CUIAutomation8, None, CLSCTX_INPROC_SERVER).ok()?;
        ui.SetConnectionTimeout(200).ok()?;
        ui.SetTransactionTimeout(180).ok()?;
        let walker = ui.RawViewWalker().ok()?;
        let mut el = ui.ElementFromPoint(POINT { x, y }).ok()?;
        for _ in 0..8 {
            if el.CurrentProcessId().ok()? != pid as i32
                || el.CurrentIsPassword().ok()?.as_bool()
                || !el.CurrentIsEnabled().ok()?.as_bool()
                || el.CurrentIsOffscreen().ok()?.as_bool()
            {
                return None;
            }
            let rect = el.CurrentBoundingRectangle().ok()?;
            if x < rect.left || x >= rect.right || y < rect.top || y >= rect.bottom {
                return None;
            }
            let ty = el.CurrentControlType().ok()?;
            if ty == UIA_MenuItemControlTypeId {
                return None;
            }
            let id = el.CurrentAutomationId().ok()?.to_string();
            let class = el.CurrentClassName().ok()?.to_string();
            if count == 1
                && kind == Kind::Start
                && (ty == UIA_EditControlTypeId || ty == UIA_ButtonControlTypeId)
                && matches!(
                    id.as_str(),
                    "SearchBox" | "SearchButton" | "SearchBoxButton" | "SearchTextBox"
                )
            {
                return Some(Some(Expect::Search));
            }
            if live && matches!(kind, Kind::Start | Kind::Search | Kind::Taskbar) {
                if ty == UIA_EditControlTypeId && kind!=Kind::Taskbar {return Some(None);}
                if ty == UIA_ButtonControlTypeId || ty == UIA_ListItemControlTypeId {
                    if let Some(e)=verified_app(&id) {return Some(Some(e));}
                }
            }
            if ty == UIA_EditControlTypeId {
                return None;
            }
            let button = ty == UIA_ButtonControlTypeId;
            let item = ty == UIA_ListItemControlTypeId;
            match kind {
                Kind::Taskbar if button && count == 1 => {
                    if (id == "StartButton"
                        && matches!(
                            class.as_str(),
                            "Start" | "StartButton" | "ToggleButton" | "Taskbar.StartButton"
                        ))
                        || (class == "Start" && id == "Start")
                    {
                        return Some(Some(Expect::Start));
                    }
                    if matches!(
                        class.as_str(),
                        "Taskbar.TaskListButtonAutomationPeer"
                            | "TaskListButton"
                            | "Taskbar.TaskListButton"
                            | "MSTaskListWClass"
                    ) {
                        return launch_id(&id).map(Some);
                    }
                    return None;
                }
                Kind::Start | Kind::Search if (button || item) && count == 1 => {
                    if let Some(e) = result_id(&id, &class) {
                        return Some(Some(e));
                    }
                }
                Kind::Desktop if item => {
                    let e = desktop_item(&el.CurrentName().ok()?.to_string(),live)?;
                    return Some((count == 2).then_some(e));
                }
                Kind::Files
                    if item
                        && class == "UIItem"
                        && folder(&el.CurrentItemType().ok()?.to_string()) =>
                {
                    return Some(None)
                }
                _ => {}
            }
            el = walker.GetParentElement(&el).ok()?;
        }
    }
    None
}
#[test]
fn local_search_rejects_command_and_privileged_targets() {
    assert!(search_name("笔记工具 2") && search_name("Sample Editor"));
    assert!(verified_app("AppListItem_Example.Reader_1234567890abc!App").is_some());
    for denied in ["cmd", "管理员", "PowerShell", "shutdown", "runas", "a/b", "a:b", "x\ny"] {
        assert!(!search_name(denied));
    }
    assert!(verified_app("Example.Reader_1234567890abc!Admin").is_none());
}
#[test]
fn shell_metadata_rejects_commands_ambiguous_paths_and_power() {
    let id = "AppListItem_Microsoft.WindowsNotepad_8wekyb3d8bbwe!App";
    assert!(result_id(id, "ListViewItem") == Some(Expect::Program("notepad".into())));
    assert!(result_id(id, "Unknown").is_none());
    assert!(matches!(
        launch_id("Appid: Microsoft.WindowsNotepad_8wekyb3d8bbwe!App"),
        Some(Expect::Program(_))
    ));
    for id in [
        "PowerButton",
        "Appid: Microsoft.WindowsTerminal_8wekyb3d8bbwe!App",
        "notepad.exe /a",
        "Appid: other!App",
    ] {
        assert!(launch_id(id).is_none());
    }
    for name in ["..", "file:stream", r"..\item", "item/child", "trailing."] {
        assert!(!normal_item(name));
    }
    assert!(folder("文件夹") && !folder("Application"));
}

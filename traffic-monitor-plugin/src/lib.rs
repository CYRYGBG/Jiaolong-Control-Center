//! TrafficMonitor 插件：在任务栏显示蛟龙游戏控制中心的读数。
//!
//! 接口是 TrafficMonitor 1.85 的插件接口（第 6 版），原文件是它源码里的 include/PluginInterface.h：
//! 插件是一个 64 位 DLL，导出 TMPluginGetInstance()，返回一个对象，对象开头的 8 个字节是函数表。
//! 这里按同样的内存布局手写函数表（主程序是 MSVC 编译的，x64 上和这里的调用约定相同）。
//!
//! 显示三个项目，可以在 TrafficMonitor 的“显示设置”里选择显示哪几个：
//!   风扇转速       处理器风扇，转/分
//!   处理器功耗墙   自动调节现在设的处理器功耗上限（W）
//!   显卡功耗       显卡的实时功耗（W），从显卡驱动读
//!
//! 数据来源：
//!   - 风扇转速、功耗墙：蛟龙游戏控制中心每秒写一次共享内存
//!     （official-src\GamingControlCenter\StatusShare.cs），这里只读。控制中心没运行时显示“--”。
//!   - 显卡功耗：nvml.dll（显卡驱动自带的接口）。
//!   插件自己不访问固件接口，也不改任何设置。
//!
//! 共享内存 Local\JiaolongControlCenterStatus，48 字节，都是小端：
//!   偏移  0  u32  标记 0x4A4C3031（"JL01"）
//!   偏移  4  u32  大小 48
//!   偏移  8  u32  版本 1
//!   偏移 12  u32  保留 0
//!   偏移 16  i64  更新时间（FILETIME，UTC），最后写
//!   偏移 24  i32  处理器风扇转速（转/分），读不到是 -1
//!   偏移 28  i32  显卡风扇转速（转/分），读不到是 -1
//!   偏移 32  i32  处理器功耗墙（W），不是自动调节在管固件时是 0
//!   偏移 36  i32  状态：0 不是自动调节在管，1 安静，2 放开
//!   偏移 40  i32  跑满的逻辑处理器个数，不知道是 -1
//!   偏移 44  i32  保留
//!
//! 主程序直接调用这里的函数，所以这里不能有恐慌（panic）：任何读不到的数都显示成“--”。

// DLL 的名字就是它在 TrafficMonitor 里显示的文件名，保持驼峰写法
#![allow(non_snake_case)]

use std::ffi::c_void;
use std::fmt::{self, Write};
use std::sync::{Mutex, MutexGuard, OnceLock};

#[link(name = "kernel32")]
extern "system" {
    fn OpenFileMappingW(desired_access: u32, inherit_handle: i32, name: *const u16) -> *mut c_void;
    fn MapViewOfFile(mapping: *mut c_void, desired_access: u32, offset_high: u32, offset_low: u32, size: usize) -> *mut c_void;
    fn UnmapViewOfFile(base: *mut c_void) -> i32;
    fn CloseHandle(handle: *mut c_void) -> i32;
    fn GetSystemTimeAsFileTime(time: *mut u64);
    fn LoadLibraryW(name: *const u16) -> *mut c_void;
    fn GetProcAddress(module: *mut c_void, name: *const u8) -> *mut c_void;
}

const FILE_MAP_READ: u32 = 0x0004;

// ------------------------------------------------------------------ 宽字符常量

/// 字符串转成 UTF-16 之后有几个 16 位单元（包括结尾的 0）。
const fn utf16_len(text: &str) -> usize {
    let bytes = text.as_bytes();
    let mut count = 0;
    let mut i = 0;
    while i < bytes.len() {
        // UTF-8 里后续字节都是 10xxxxxx 开头，不是的就是一个字符的开始
        if (bytes[i] & 0xC0) != 0x80 {
            count += 1;
        }
        i += 1;
    }
    count + 1
}

/// 编译期把字符串转成以 0 结尾的 UTF-16 数组。
const fn wide<const N: usize>(text: &str) -> [u16; N] {
    let bytes = text.as_bytes();
    let mut out = [0u16; N];
    let mut i = 0;
    let mut written = 0;
    while i < bytes.len() {
        let first = bytes[i] as u32;
        let (mut code, continuation) = if (first & 0xE0) == 0xC0 {
            (first & 0x1F, 1)
        } else if (first & 0xF0) == 0xE0 {
            (first & 0x0F, 2)
        } else if (first & 0xF8) == 0xF0 {
            (first & 0x07, 3)
        } else {
            (first & 0x7F, 0)
        };
        let mut k = 0;
        while k < continuation {
            k += 1;
            code = (code << 6) | (bytes[i + k] as u32 & 0x3F);
        }
        i += continuation + 1;
        if code >= 0x10000 {
            // 基本平面以外的字符要两个单元；这里的文字用不到，放不下就停
            if written + 2 > N - 1 {
                break;
            }
            let pair = code - 0x10000;
            out[written] = (0xD800 + (pair >> 10)) as u16;
            out[written + 1] = (0xDC00 + (pair & 0x3FF)) as u16;
            written += 2;
        } else {
            if written + 1 > N - 1 {
                break;
            }
            out[written] = code as u16;
            written += 1;
        }
    }
    out
}

macro_rules! wide {
    ($text:expr) => {
        &wide::<{ utf16_len($text) }>($text) as &[u16]
    };
}

const PLUGIN_NAME: &[u16] = wide!("蛟龙风扇和功耗");
const PLUGIN_DESCRIPTION: &[u16] = wide!("显示蛟龙游戏控制中心的风扇转速、处理器功耗墙和显卡功耗");
const PLUGIN_VERSION: &[u16] = wide!("0.1");
/// 空串。必须指向一个真实的 0：空切片的指针是个无效地址（2），主程序照着读会出错。
const EMPTY: &[u16] = &[0];

const STATUS_MAPPING: &[u16] = wide!("Local\\JiaolongControlCenterStatus");
const NVML_LIBRARY: &[u16] = wide!("nvml.dll");

/// API 版本。TrafficMonitor 1.85.1 的插件接口是第 6 版（第 7 版多了一个函数，这里不报 7，主程序就不会去调它）。
const API_VERSION: i32 = 6;

// ------------------------------------------------------------------ 接口的函数表

type Text = *const u16;

/// IPluginItem：一个显示项目。
#[repr(C)]
struct ItemVTable {
    get_name: unsafe extern "C" fn(*const Item) -> Text,
    get_id: unsafe extern "C" fn(*const Item) -> Text,
    get_label: unsafe extern "C" fn(*const Item) -> Text,
    get_value: unsafe extern "C" fn(*const Item) -> Text,
    get_sample: unsafe extern "C" fn(*const Item) -> Text,
    is_custom_draw: unsafe extern "C" fn(*const Item) -> bool,
    get_width: unsafe extern "C" fn(*const Item) -> i32,
    draw_item: unsafe extern "C" fn(*const Item, *mut c_void, i32, i32, i32, i32, bool),
    get_width_ex: unsafe extern "C" fn(*const Item, *mut c_void) -> i32,
    on_mouse_event: unsafe extern "C" fn(*mut Item, i32, i32, i32, *mut c_void, i32) -> i32,
    on_keyboard_event: unsafe extern "C" fn(*mut Item, i32, bool, bool, bool, *mut c_void, i32) -> i32,
    on_item_info: unsafe extern "C" fn(*mut Item, i32, *mut c_void, *mut c_void) -> *mut c_void,
    is_draw_graph: unsafe extern "C" fn(*const Item) -> i32,
    get_graph_value: unsafe extern "C" fn(*const Item) -> f32,
}

/// ITMPlugin：插件本身。函数顺序必须和 PluginInterface.h 里的声明顺序一致。
#[repr(C)]
struct PluginVTable {
    api_version: unsafe extern "C" fn(*const Plugin) -> i32,
    get_item: unsafe extern "C" fn(*const Plugin, i32) -> *mut Item,
    data_required: unsafe extern "C" fn(*mut Plugin),
    show_options: unsafe extern "C" fn(*mut Plugin, *mut c_void) -> i32,
    get_info: unsafe extern "C" fn(*const Plugin, i32) -> Text,
    on_monitor_info: unsafe extern "C" fn(*mut Plugin, *const c_void),
    get_tooltip: unsafe extern "C" fn(*mut Plugin) -> Text,
    on_extended_info: unsafe extern "C" fn(*mut Plugin, i32, Text),
    get_icon: unsafe extern "C" fn(*mut Plugin) -> *mut c_void,
    get_command_count: unsafe extern "C" fn(*const Plugin) -> i32,
    get_command_name: unsafe extern "C" fn(*const Plugin, i32) -> Text,
    get_command_icon: unsafe extern "C" fn(*const Plugin, i32) -> *mut c_void,
    on_plugin_command: unsafe extern "C" fn(*mut Plugin, i32, *mut c_void, *mut c_void),
    is_command_checked: unsafe extern "C" fn(*const Plugin, i32) -> i32,
}

#[repr(C)]
struct Item {
    vtable: &'static ItemVTable,
    kind: Kind,
}

#[derive(Clone, Copy)]
#[repr(u8)]
enum Kind {
    Fan,
    PowerLimit,
    GpuPower,
}

#[repr(C)]
pub struct Plugin {
    vtable: &'static PluginVTable,
}

struct ItemText {
    name: &'static [u16],
    id: &'static [u16],
    label: &'static [u16],
    sample: &'static [u16],
}

const ITEMS: [Item; 3] = [
    Item { vtable: &ITEM_VTABLE, kind: Kind::Fan },
    Item { vtable: &ITEM_VTABLE, kind: Kind::PowerLimit },
    Item { vtable: &ITEM_VTABLE, kind: Kind::GpuPower },
];

const PLUGIN: Plugin = Plugin { vtable: &PLUGIN_VTABLE };

const FAN_NAME: &[u16] = wide!("风扇转速");
const FAN_ID: &[u16] = wide!("jiaolong_fan");
const FAN_LABEL: &[u16] = wide!("风扇: ");
const FAN_SAMPLE: &[u16] = wide!("8888转");
const LIMIT_NAME: &[u16] = wide!("处理器功耗墙");
const LIMIT_ID: &[u16] = wide!("jiaolong_power_limit");
const LIMIT_LABEL: &[u16] = wide!("功耗墙: ");
const LIMIT_SAMPLE: &[u16] = wide!("888W");
const GPU_NAME: &[u16] = wide!("显卡功耗");
const GPU_ID: &[u16] = wide!("jiaolong_gpu_power");
const GPU_LABEL: &[u16] = wide!("显卡功耗: ");
const GPU_SAMPLE: &[u16] = wide!("888.8W");

fn item_text(kind: Kind) -> ItemText {
    match kind {
        Kind::Fan => ItemText {
            name: FAN_NAME,
            id: FAN_ID,
            label: FAN_LABEL,
            sample: FAN_SAMPLE,
        },
        Kind::PowerLimit => ItemText {
            name: LIMIT_NAME,
            id: LIMIT_ID,
            label: LIMIT_LABEL,
            sample: LIMIT_SAMPLE,
        },
        Kind::GpuPower => ItemText {
            name: GPU_NAME,
            id: GPU_ID,
            label: GPU_LABEL,
            sample: GPU_SAMPLE,
        },
    }
}

// ------------------------------------------------------------------ 文字的存放

const TEXT_LENGTH: usize = 32;
const TOOLTIP_LENGTH: usize = 320;
/// 每种文字留几格轮流写。主程序拿着这一拍返回的指针画图，下一拍换另一格写，原来那格不会被马上覆盖。
const RING: usize = 4;

/// 往固定长度的 UTF-16 数组里写文字；放不下就停（结尾的 0 保留）。
struct Utf16Buffer<'a, const N: usize> {
    text: &'a mut [u16; N],
    length: usize,
}

impl<const N: usize> fmt::Write for Utf16Buffer<'_, N> {
    fn write_str(&mut self, part: &str) -> fmt::Result {
        for unit in part.encode_utf16() {
            if self.length + 1 >= N {
                return Err(fmt::Error);
            }
            self.text[self.length] = unit;
            self.length += 1;
        }
        Ok(())
    }
}

struct TextRing<const N: usize> {
    slots: [[u16; N]; RING],
    current: usize,
}

impl<const N: usize> TextRing<N> {
    const fn new() -> Self {
        TextRing {
            slots: [[0; N]; RING],
            current: 0,
        }
    }

    fn set(&mut self, text: &mut dyn FnMut(&mut Utf16Buffer<N>)) {
        self.current = (self.current + 1) % RING;
        let slot = &mut self.slots[self.current];
        *slot = [0; N];
        text(&mut Utf16Buffer {
            text: slot,
            length: 0,
        });
    }

    fn get(&self) -> Text {
        self.slots[self.current].as_ptr()
    }
}

/// 控制中心写来的状态。
#[derive(Clone, Copy)]
struct Status {
    fan_cpu: i32,
    fan_gpu: i32,
    power_limit: i32,
    state: i32,
    busy: i32,
}

struct State {
    fan: TextRing<TEXT_LENGTH>,
    power_limit: TextRing<TEXT_LENGTH>,
    gpu_power: TextRing<TEXT_LENGTH>,
    tooltip: TextRing<TOOLTIP_LENGTH>,
    /// 最近一次读到的状态和读到它的时间（FILETIME）。控制中心那一拍没写成功时沿用几秒。
    last: Option<(Status, i64)>,
}

static STATE: Mutex<State> = Mutex::new(State {
    fan: TextRing::new(),
    power_limit: TextRing::new(),
    gpu_power: TextRing::new(),
    tooltip: TextRing::new(),
    last: None,
});

/// 值放不了那么久也算旧：控制中心每秒写一次。
const FRESH_LIMIT: i64 = 5 * 10_000_000;

fn lock_state() -> MutexGuard<'static, State> {
    // 这里的代码不会恐慌；万一锁被标成“出过错”，里面的数据仍然完整可用
    STATE.lock().unwrap_or_else(|error| error.into_inner())
}

fn now() -> i64 {
    let mut time = 0u64;
    unsafe { GetSystemTimeAsFileTime(&mut time) };
    time as i64
}

fn i32_at(bytes: &[u8], offset: usize) -> Option<i32> {
    Some(i32::from_le_bytes(bytes.get(offset..offset + 4)?.try_into().ok()?))
}

fn i64_at(bytes: &[u8], offset: usize) -> Option<i64> {
    Some(i64::from_le_bytes(bytes.get(offset..offset + 8)?.try_into().ok()?))
}

/// 读一次共享内存。控制中心超过 5 秒没写、或者格式不对，都当作读不到。
fn read_status() -> Option<Status> {
    const SIZE: usize = 48;
    unsafe {
        let mapping = OpenFileMappingW(FILE_MAP_READ, 0, STATUS_MAPPING.as_ptr());
        if mapping.is_null() {
            return None;
        }
        let view = MapViewOfFile(mapping, FILE_MAP_READ, 0, 0, SIZE);
        let status = if view.is_null() {
            None
        } else {
            let bytes = std::slice::from_raw_parts(view as *const u8, SIZE);
            let fresh = i64_at(bytes, 16).is_some_and(|updated| now() - updated <= FRESH_LIMIT);
            let status = if fresh && i32_at(bytes, 0) == Some(0x4A4C3031) && i32_at(bytes, 4) == Some(SIZE as i32) && i32_at(bytes, 8) == Some(1) {
                Some(Status {
                    fan_cpu: i32_at(bytes, 24).unwrap_or(-1),
                    fan_gpu: i32_at(bytes, 28).unwrap_or(-1),
                    power_limit: i32_at(bytes, 32).unwrap_or(0),
                    state: i32_at(bytes, 36).unwrap_or(0),
                    busy: i32_at(bytes, 40).unwrap_or(-1),
                })
            } else {
                None
            };
            UnmapViewOfFile(view);
            status
        };
        CloseHandle(mapping);
        status
    }
}

fn current_status() -> Option<Status> {
    let time = now();
    read_status().or_else(|| {
        STATE
            .lock()
            .unwrap_or_else(|error| error.into_inner())
            .last
            .filter(|(_, seen)| time - *seen <= FRESH_LIMIT)
            .map(|(status, _)| status)
    })
}

fn rpm_text(value: i32) -> String {
    if value >= 0 {
        value.to_string()
    } else {
        "--".to_string()
    }
}

// ------------------------------------------------------------------ 显卡功耗

type NvmlInit = unsafe extern "C" fn() -> i32;
type NvmlDeviceByIndex = unsafe extern "C" fn(u32, *mut *mut c_void) -> i32;
type NvmlPowerUsage = unsafe extern "C" fn(*mut c_void, *mut u32) -> i32;

/// nvml.dll 里用到的三个函数。这里只初始化、不调用 nvmlShutdown，免得影响 TrafficMonitor 自己对 nvml 的使用。
struct Nvml {
    init: NvmlInit,
    device_by_index: NvmlDeviceByIndex,
    power_usage: NvmlPowerUsage,
}

static NVML: OnceLock<Option<Nvml>> = OnceLock::new();

unsafe fn symbol(module: *mut c_void, name: &[u8]) -> Option<*mut c_void> {
    if module.is_null() {
        return None;
    }
    let address = GetProcAddress(module, name.as_ptr());
    if address.is_null() {
        None
    } else {
        Some(address)
    }
}

unsafe fn read_nvml_power(nvml: &Nvml) -> i32 {
    // 每次重新取句柄：TrafficMonitor 关掉再打开显卡温度时会把 nvml 复位，原来的句柄就不能用了
    let mut device = std::ptr::null_mut();
    if (nvml.device_by_index)(0, &mut device) != 0 {
        return -1;
    }
    let mut milliwatts = 0u32;
    if (nvml.power_usage)(device, &mut milliwatts) != 0 {
        return -1;
    }
    milliwatts as i32
}

/// 显卡功耗（W）。读不到时是 None。
fn gpu_power() -> Option<f64> {
    let nvml = NVML.get_or_init(|| unsafe {
        let library = LoadLibraryW(NVML_LIBRARY.as_ptr());
        let nvml = Nvml {
            init: std::mem::transmute(symbol(library, b"nvmlInit_v2\0")?),
            device_by_index: std::mem::transmute(symbol(library, b"nvmlDeviceGetHandleByIndex_v2\0")?),
            power_usage: std::mem::transmute(symbol(library, b"nvmlDeviceGetPowerUsage\0")?),
        };
        if (nvml.init)() != 0 {
            return None;
        }
        Some(nvml)
    });
    let nvml = nvml.as_ref()?;
    let mut milliwatts = unsafe { read_nvml_power(nvml) };
    if milliwatts < 0 {
        // 被 TrafficMonitor 复位过：重新初始化（可以重复调用）再读一次
        if unsafe { (nvml.init)() } != 0 {
            return None;
        }
        milliwatts = unsafe { read_nvml_power(nvml) };
    }
    if milliwatts < 0 {
        return None;
    }
    Some(milliwatts as f64 / 1000.0)
}

// ------------------------------------------------------------------ 插件的函数

/// 主程序每隔一秒左右调用一次：在这里取数据并写好要显示的文字。
/// 取数值的函数可能被调用得很频繁，所以不在那种函数里取数据。
unsafe extern "C" fn data_required(_this: *mut Plugin) {
    let status = current_status();
    let gpu_watts = gpu_power();
    let mut state = lock_state();
    if let Some(value) = status {
        state.last = Some((value, now()));
    }
    let fan_cpu = status.map(|value| value.fan_cpu).filter(|rpm| *rpm >= 0);
    state.fan.set(&mut |text| {
        let _ = match fan_cpu {
            Some(rpm) => write!(text, "{}转", rpm),
            None => text.write_str("--"),
        };
    });
    let power_limit = status.map(|value| value.power_limit).filter(|watts| *watts > 0);
    state.power_limit.set(&mut |text| {
        let _ = match power_limit {
            Some(watts) => write!(text, "{}W", watts),
            None => text.write_str("--"),
        };
    });
    state.gpu_power.set(&mut |text| {
        let _ = match gpu_watts {
            Some(watts) => write!(text, "{:.1}W", watts),
            None => text.write_str("--"),
        };
    });
    // 鼠标提示：几项放在一起
    state.tooltip.set(&mut |text| {
        let _ = match status {
            Some(value) => {
                let head = write!(text, "处理器风扇 {} 转，显卡风扇 {} 转", rpm_text(value.fan_cpu), rpm_text(value.fan_gpu));
                let tail = match (value.state, value.power_limit) {
                    (1, watts) if watts > 0 => write!(text, "；功耗墙 {} W（安静状态）", watts),
                    (2, watts) if watts > 0 => {
                        let line = write!(text, "；功耗墙 {} W（放开状态）", watts);
                        if value.busy >= 0 {
                            line.and(write!(text, "，{} 个逻辑处理器跑满", value.busy))
                        } else {
                            line
                        }
                    }
                    _ => text.write_str("；功耗墙：现在不是自动调节在管"),
                };
                head.and(tail)
            }
            None => text.write_str("蛟龙游戏控制中心没有运行，风扇转速和功耗墙读不到"),
        };
        if let Some(watts) = gpu_watts {
            let _ = write!(text, "；显卡功耗 {:.1} W", watts);
        }
    });
}

unsafe extern "C" fn plugin_api_version(_this: *const Plugin) -> i32 {
    API_VERSION
}

unsafe extern "C" fn plugin_get_item(_this: *const Plugin, index: i32) -> *mut Item {
    match usize::try_from(index).ok().and_then(|index| ITEMS.get(index)) {
        Some(item) => item as *const Item as *mut Item,
        None => std::ptr::null_mut(),
    }
}

/// 2 = 没有提供选项设置对话框。
unsafe extern "C" fn plugin_show_options(_this: *mut Plugin, _parent: *mut c_void) -> i32 {
    2
}

/// 插件信息：0 名称，1 描述，2 作者，3 版权，4 版本，5 主页。
unsafe extern "C" fn plugin_get_info(_this: *const Plugin, index: i32) -> Text {
    let text: &[u16] = match index {
        0 => PLUGIN_NAME,
        1 => PLUGIN_DESCRIPTION,
        4 => PLUGIN_VERSION,
        _ => EMPTY,
    };
    text.as_ptr()
}

unsafe extern "C" fn plugin_get_tooltip(_this: *mut Plugin) -> Text {
    lock_state().tooltip.get()
}

// ------------------------------------------------------------------ 用不到的接口函数（都写成空实现）

unsafe extern "C" fn plugin_no_monitor(_this: *mut Plugin, _info: *const c_void) {}

unsafe extern "C" fn plugin_no_icon(_this: *mut Plugin) -> *mut c_void {
    std::ptr::null_mut()
}

unsafe extern "C" fn plugin_no_commands(_this: *const Plugin) -> i32 {
    0
}

unsafe extern "C" fn plugin_no_command_name(_this: *const Plugin, _index: i32) -> Text {
    EMPTY.as_ptr()
}

unsafe extern "C" fn plugin_no_command_icon(_this: *const Plugin, _index: i32) -> *mut c_void {
    std::ptr::null_mut()
}

unsafe extern "C" fn plugin_no_command(_this: *mut Plugin, _index: i32, _window: *mut c_void, _parameter: *mut c_void) {}

unsafe extern "C" fn plugin_nothing_checked(_this: *const Plugin, _index: i32) -> i32 {
    0
}

static PLUGIN_VTABLE: PluginVTable = PluginVTable {
    api_version: plugin_api_version,
    get_item: plugin_get_item,
    data_required: data_required,
    show_options: plugin_show_options,
    get_info: plugin_get_info,
    on_monitor_info: plugin_no_monitor,
    get_tooltip: plugin_get_tooltip,
    on_extended_info: plugin_no_extended_info,
    get_icon: plugin_no_icon,
    get_command_count: plugin_no_commands,
    get_command_name: plugin_no_command_name,
    get_command_icon: plugin_no_command_icon,
    on_plugin_command: plugin_no_command,
    is_command_checked: plugin_nothing_checked,
};

unsafe extern "C" fn plugin_no_extended_info(_this: *mut Plugin, _index: i32, _data: Text) {}

unsafe extern "C" fn item_get_name(this: *const Item) -> Text {
    item_text(unsafe { (*this).kind }).name.as_ptr()
}

unsafe extern "C" fn item_get_id(this: *const Item) -> Text {
    item_text(unsafe { (*this).kind }).id.as_ptr()
}

unsafe extern "C" fn item_get_label(this: *const Item) -> Text {
    item_text(unsafe { (*this).kind }).label.as_ptr()
}

unsafe extern "C" fn item_get_value(this: *const Item) -> Text {
    let state = lock_state();
    match unsafe { (*this).kind } {
        Kind::Fan => state.fan.get(),
        Kind::PowerLimit => state.power_limit.get(),
        Kind::GpuPower => state.gpu_power.get(),
    }
}

unsafe extern "C" fn item_get_sample(this: *const Item) -> Text {
    item_text(unsafe { (*this).kind }).sample.as_ptr()
}

unsafe extern "C" fn item_no_custom_draw(_this: *const Item) -> bool {
    false
}

unsafe extern "C" fn item_zero_width(_this: *const Item) -> i32 {
    0
}

unsafe extern "C" fn item_no_draw(_this: *const Item, _dc: *mut c_void, _x: i32, _y: i32, _w: i32, _h: i32, _dark: bool) {}

unsafe extern "C" fn item_zero_width_ex(_this: *const Item, _dc: *mut c_void) -> i32 {
    0
}

unsafe extern "C" fn item_mouse(_this: *mut Item, _kind: i32, _x: i32, _y: i32, _window: *mut c_void, _flags: i32) -> i32 {
    0
}

unsafe extern "C" fn item_keyboard(_this: *mut Item, _key: i32, _ctrl: bool, _shift: bool, _alt: bool, _window: *mut c_void, _flags: i32) -> i32 {
    0
}

unsafe extern "C" fn item_no_info(_this: *mut Item, _kind: i32, _first: *mut c_void, _second: *mut c_void) -> *mut c_void {
    std::ptr::null_mut()
}

unsafe extern "C" fn item_no_graph(_this: *const Item) -> i32 {
    0
}

unsafe extern "C" fn item_no_graph_value(_this: *const Item) -> f32 {
    0.0
}

static ITEM_VTABLE: ItemVTable = ItemVTable {
    get_name: item_get_name,
    get_id: item_get_id,
    get_label: item_get_label,
    get_value: item_get_value,
    get_sample: item_get_sample,
    is_custom_draw: item_no_custom_draw,
    get_width: item_zero_width,
    draw_item: item_no_draw,
    get_width_ex: item_zero_width_ex,
    on_mouse_event: item_mouse,
    on_keyboard_event: item_keyboard,
    on_item_info: item_no_info,
    is_draw_graph: item_no_graph,
    get_graph_value: item_no_graph_value,
};

/// 主程序要求导出的唯一函数：返回插件对象（一个全局对象，程序结束前不释放）。
#[no_mangle]
pub extern "C" fn TMPluginGetInstance() -> *mut Plugin {
    &PLUGIN as *const Plugin as *mut Plugin
}
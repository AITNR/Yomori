// 本地时间格式化。对齐全项目既有口径：
//   - `updatedAt` 用 ISO 8601、**7 位小数**、带时区偏移（对齐 .NET `DateTime` 的 tick 精度）；
//   - 日志行时间用 `HH:mm:ss`（对齐 `FormatHelper.NowTimeText`）。
//
// 为什么不引 chrono：需要的只有这三件事，Win32 的 FILETIME 本身就是 100ns 计数，
// 取低位正好是 7 位小数，不用做任何换算。

#[repr(C)]
#[derive(Default, Clone, Copy)]
struct FileTime {
    low: u32,
    high: u32,
}

#[repr(C)]
#[derive(Default)]
struct SystemTime {
    year: u16,
    month: u16,
    day_of_week: u16,
    day: u16,
    hour: u16,
    minute: u16,
    second: u16,
    milliseconds: u16,
}

#[link(name = "kernel32")]
unsafe extern "system" {
    fn GetSystemTimePreciseAsFileTime(time: *mut FileTime);
    fn FileTimeToLocalFileTime(time: *const FileTime, local: *mut FileTime) -> i32;
    fn FileTimeToSystemTime(time: *const FileTime, result: *mut SystemTime) -> i32;
}

const TICKS_PER_SECOND: i64 = 10_000_000;
const TICKS_PER_MINUTE: i64 = 600_000_000;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct LocalNow {
    pub year: u16,
    pub month: u16,
    pub day: u16,
    pub hour: u16,
    pub minute: u16,
    pub second: u16,
    /// 秒内 100ns 计数（0..9_999_999），正好对应 7 位小数。
    pub fraction_100ns: u32,
    /// 本地相对 UTC 的分钟偏移（东八区 = 480）。
    pub offset_minutes: i32,
}

pub fn local_now() -> LocalNow {
    unsafe {
        let mut utc = FileTime::default();
        GetSystemTimePreciseAsFileTime(&mut utc);

        let mut local = FileTime::default();
        if FileTimeToLocalFileTime(&utc, &mut local) == 0 {
            local = utc;
        }

        let mut parts = SystemTime::default();
        if FileTimeToSystemTime(&local, &mut parts) == 0 {
            return LocalNow {
                year: 1970, month: 1, day: 1, hour: 0, minute: 0, second: 0,
                fraction_100ns: 0, offset_minutes: 0,
            };
        }

        let local_ticks = ticks(&local);
        let offset_minutes = ((local_ticks - ticks(&utc)) / TICKS_PER_MINUTE) as i32;

        LocalNow {
            year: parts.year,
            month: parts.month,
            day: parts.day,
            hour: parts.hour,
            minute: parts.minute,
            second: parts.second,
            fraction_100ns: (local_ticks % TICKS_PER_SECOND) as u32,
            offset_minutes,
        }
    }
}

fn ticks(time: &FileTime) -> i64 {
    ((time.high as i64) << 32) | (time.low as i64)
}

impl LocalNow {
    /// `2026-12-01T00:38:58.1234567+08:00`
    pub fn iso8601(&self) -> String {
        let sign = if self.offset_minutes < 0 { '-' } else { '+' };
        let offset = self.offset_minutes.abs();
        format!(
            "{:04}-{:02}-{:02}T{:02}:{:02}:{:02}.{:07}{}{:02}:{:02}",
            self.year, self.month, self.day,
            self.hour, self.minute, self.second,
            self.fraction_100ns,
            sign, offset / 60, offset % 60
        )
    }

    /// `00:38:58`
    pub fn hhmmss(&self) -> String {
        format!("{:02}:{:02}:{:02}", self.hour, self.minute, self.second)
    }

    /// `2026-12-01`
    pub fn date_text(&self) -> String {
        format!("{:04}-{:02}-{:02}", self.year, self.month, self.day)
    }

    /// `2026-12-01 00:38:58`（统计里 `LastTime` 的口径，对齐 `DateTime.ToString("yyyy-MM-dd HH:mm:ss")`）
    pub fn date_time_text(&self) -> String {
        format!("{} {}", self.date_text(), self.hhmmss())
    }
}

pub fn now_iso8601() -> String { local_now().iso8601() }
pub fn now_hhmmss() -> String { local_now().hhmmss() }
pub fn today() -> String { local_now().date_text() }
pub fn now_date_time() -> String { local_now().date_time_text() }

/// `MM:SS`，超过一小时才升到 `HH:MM:SS`（对齐 `FormatHelper.FormatSeconds`）。
pub fn format_seconds(seconds: i64) -> String {
    let total = seconds.max(0);
    let hours = total / 3600;
    let minutes = (total % 3600) / 60;
    let secs = total % 60;
    if hours > 0 {
        format!("{hours:02}:{minutes:02}:{secs:02}")
    } else {
        format!("{minutes:02}:{secs:02}")
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn iso8601_has_seven_digit_fraction_and_offset() {
        let text = now_iso8601();
        // 长度：19（日期时间）+ 1（点）+ 7（小数）+ 6（+08:00）= 33
        assert_eq!(text.len(), 33, "格式不对：{text}");
        assert_eq!(&text[4..5], "-");
        assert_eq!(&text[10..11], "T");
        assert_eq!(&text[19..20], ".");
        let fraction = &text[20..27];
        assert!(fraction.chars().all(|ch| ch.is_ascii_digit()), "小数位必须是 7 位数字：{fraction}");
        let sign = &text[27..28];
        assert!(sign == "+" || sign == "-", "缺时区符号：{text}");
        assert_eq!(&text[30..31], ":");
    }

    #[test]
    fn offset_is_plausible() {
        let now = local_now();
        assert!(now.offset_minutes >= -12 * 60 && now.offset_minutes <= 14 * 60,
            "时区偏移不像话：{} 分钟", now.offset_minutes);
        assert!(now.year >= 2024, "年份不对：{}", now.year);
        assert!(now.month >= 1 && now.month <= 12);
        assert!(now.day >= 1 && now.day <= 31);
    }

    #[test]
    fn hhmmss_matches_iso() {
        let now = local_now();
        assert_eq!(now.hhmmss(), now.iso8601()[11..19].to_string());
        assert_eq!(now.date_text(), now.iso8601()[..10].to_string());
    }

    #[test]
    fn format_seconds_switches_at_one_hour() {
        assert_eq!(format_seconds(0), "00:00");
        assert_eq!(format_seconds(59), "00:59");
        assert_eq!(format_seconds(61), "01:01");
        assert_eq!(format_seconds(3599), "59:59");
        assert_eq!(format_seconds(3600), "01:00:00");
        assert_eq!(format_seconds(3725), "01:02:05");
        assert_eq!(format_seconds(-5), "00:00");
    }
}

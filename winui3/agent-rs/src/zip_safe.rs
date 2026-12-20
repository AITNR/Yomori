//! 受信组件 ZIP 的最小安全解压器：仅支持 stored/deflate，拒绝加密、Zip64、
//! 符号链接、越界路径、重复项和超限输出。组件 zip 由固定工作流构建，目标端只
//! 接受清单固定摘要与字节数的文件，因此这里不需要通用归档格式兼容性。

use std::collections::HashSet;
use std::fs::{self, File, OpenOptions};
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::Path;

const MAX_ENTRIES: usize = 20_000;
const MAX_TOTAL_BYTES: u64 = 2 * 1024 * 1024 * 1024;
const MAX_ENTRY_BYTES: u64 = 512 * 1024 * 1024;
const MAX_NAME_BYTES: usize = 240;
const MAX_CENTRAL_BYTES: u64 = 64 * 1024 * 1024;

const RESERVED: &[&str] = &[
    "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
    "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
];

fn invalid(message: &str) -> String {
    format!("组件压缩包无效：{message}")
}

pub fn validate_entry_name(raw: &[u8]) -> Result<String, String> {
    if raw.is_empty() || raw.len() > MAX_NAME_BYTES {
        return Err(invalid("条目路径长度无效"));
    }
    let name = std::str::from_utf8(raw).map_err(|_| invalid("条目路径不是 UTF-8"))?;
    if name.ends_with('/') {
        return Err(invalid("不支持目录条目"));
    }
    for ch in name.chars() {
        if (ch as u32) < 0x20 || ch == '\\' || matches!(ch, '<' | '>' | ':' | '"' | '|' | '?' | '*') {
            return Err(invalid("条目路径含非法字符"));
        }
    }
    if name.starts_with('/') || name.contains("//") {
        return Err(invalid("条目路径不是受控相对路径"));
    }
    for part in name.split('/') {
        if part.is_empty() || part == "." || part == ".." {
            return Err(invalid("条目路径包含越界片段"));
        }
        if part.ends_with('.') || part.ends_with(' ') {
            return Err(invalid("条目路径以点或空格结尾"));
        }
        let stem = part.split('.').next().unwrap_or(part).to_ascii_uppercase();
        if RESERVED.contains(&stem.as_str()) {
            return Err(invalid("条目路径使用了保留文件名"));
        }
    }
    Ok(name.to_string())
}

fn u16_at(data: &[u8], offset: usize) -> Result<u16, String> {
    let bytes: [u8; 2] = data.get(offset..offset + 2).ok_or_else(|| invalid("中央目录截断"))?
        .try_into().unwrap();
    Ok(u16::from_le_bytes(bytes))
}

fn u32_at(data: &[u8], offset: usize) -> Result<u32, String> {
    let bytes: [u8; 4] = data.get(offset..offset + 4).ok_or_else(|| invalid("中央目录截断"))?
        .try_into().unwrap();
    Ok(u32::from_le_bytes(bytes))
}

struct Entry {
    name: String,
    flags: u16,
    method: u16,
    crc: u32,
    compressed: u64,
    uncompressed: u64,
    local_offset: u64,
}

struct Crc32(u32);

impl Crc32 {
    fn new() -> Self { Self(0xffff_ffff) }
    fn update(&mut self, data: &[u8]) {
        let mut crc = self.0;
        for &byte in data {
            crc ^= u32::from(byte);
            for _ in 0..8 {
                crc = if crc & 1 != 0 { (crc >> 1) ^ 0xedb8_8320 } else { crc >> 1 };
            }
        }
        self.0 = crc;
    }
    fn finish(self) -> u32 { !self.0 }
}

/// 解压到空目录；失败由调用方删除该临时目录，绝不改已有安装。
pub fn extract_zip(
    zip_path: &Path,
    destination: &Path,
    should_cancel: &dyn Fn() -> bool,
) -> Result<(), String> {
    if destination.exists() {
        return Err(invalid("临时解压目录已存在"));
    }
    fs::create_dir_all(destination).map_err(|error| format!("创建临时解压目录失败：{error}"))?;
    let mut file = File::open(zip_path).map_err(|error| format!("打开组件压缩包失败：{error}"))?;
    let length = file.metadata().map_err(|error| format!("读取组件压缩包信息失败：{error}"))?.len();
    if length < 22 {
        return Err(invalid("文件过短"));
    }
    let tail_len = length.min(65_557) as usize;
    file.seek(SeekFrom::Start(length - tail_len as u64)).map_err(|e| e.to_string())?;
    let mut tail = vec![0u8; tail_len];
    file.read_exact(&mut tail).map_err(|e| e.to_string())?;
    let eocd = (0..=tail_len - 22).rev().find(|&i| tail[i..i + 4] == [0x50, 0x4b, 0x05, 0x06])
        .ok_or_else(|| invalid("缺少中央目录结束标记"))?;
    if u16_at(&tail, eocd + 4)? != 0 || u16_at(&tail, eocd + 6)? != 0 {
        return Err(invalid("不支持分卷压缩包"));
    }
    let entries_on_disk = u16_at(&tail, eocd + 8)? as usize;
    let entries_total = u16_at(&tail, eocd + 10)? as usize;
    if entries_total == 0 || entries_total != entries_on_disk || entries_total > MAX_ENTRIES {
        return Err(invalid("条目数量无效"));
    }
    let central_size = u32_at(&tail, eocd + 12)? as u64;
    let central_offset = u32_at(&tail, eocd + 16)? as u64;
    let eocd_offset = length - tail_len as u64 + eocd as u64;
    if central_size == u64::from(u32::MAX) || central_offset == u64::from(u32::MAX)
        || central_size == 0 || central_size > MAX_CENTRAL_BYTES
        || central_offset.saturating_add(central_size) > eocd_offset
    {
        return Err(invalid("中央目录范围无效或不支持 Zip64"));
    }
    let mut central = vec![0u8; central_size as usize];
    file.seek(SeekFrom::Start(central_offset)).map_err(|e| e.to_string())?;
    file.read_exact(&mut central).map_err(|e| e.to_string())?;

    let mut cursor = 0usize;
    let mut entries = Vec::with_capacity(entries_total);
    let mut seen_names = HashSet::new();
    let mut total_uncompressed = 0u64;
    for _ in 0..entries_total {
        if cursor + 46 > central.len() || u32_at(&central, cursor)? != 0x0201_4b50 {
            return Err(invalid("中央目录条目头无效"));
        }
        let made_by = u16_at(&central, cursor + 4)?;
        let flags = u16_at(&central, cursor + 8)?;
        let method = u16_at(&central, cursor + 10)?;
        let crc = u32_at(&central, cursor + 16)?;
        let compressed = u32_at(&central, cursor + 20)? as u64;
        let uncompressed = u32_at(&central, cursor + 24)? as u64;
        let name_len = u16_at(&central, cursor + 28)? as usize;
        let extra_len = u16_at(&central, cursor + 30)? as usize;
        let comment_len = u16_at(&central, cursor + 32)? as usize;
        let external = u32_at(&central, cursor + 38)?;
        let local_offset = u32_at(&central, cursor + 42)? as u64;
        let name_start = cursor + 46;
        let next = name_start.checked_add(name_len).and_then(|v| v.checked_add(extra_len))
            .and_then(|v| v.checked_add(comment_len)).ok_or_else(|| invalid("中央目录条目越界"))?;
        if next > central.len() {
            return Err(invalid("中央目录条目越界"));
        }
        if flags & (0x0001 | 0x0008 | 0x0040 | 0x2000) != 0 || flags & !0x0800 != 0 {
            return Err(invalid("不支持加密或数据描述符条目"));
        }
        if method != 0 && method != 8 {
            return Err(invalid("不支持的压缩方法"));
        }
        if compressed == u64::from(u32::MAX) || uncompressed == u64::from(u32::MAX) {
            return Err(invalid("不支持 Zip64 条目"));
        }
        if compressed > MAX_ENTRY_BYTES || uncompressed > MAX_ENTRY_BYTES {
            return Err(invalid("单条目超过大小上限"));
        }
        let extra = &central[name_start + name_len..name_start + name_len + extra_len];
        if extra.windows(2).step_by(4).any(|pair| pair == &[0x01, 0x00][..]) {
            return Err(invalid("不支持 Zip64 扩展字段"));
        }
        if external & 0x10 != 0 {
            return Err(invalid("不支持目录条目"));
        }
        let mode = external >> 16;
        if mode != 0 {
            let kind = mode & 0xf000;
            if kind == 0x4000 {
                return Err(invalid("不支持目录条目"));
            }
            if kind != 0 && kind != 0x8000 {
                return Err(invalid("拒绝符号链接或特殊文件条目"));
            }
        }
        let _ = made_by;
        let name = validate_entry_name(&central[name_start..name_start + name_len])?;
        if !seen_names.insert(name.to_ascii_lowercase()) {
            return Err(invalid("条目路径重复"));
        }
        total_uncompressed = total_uncompressed.checked_add(uncompressed)
            .ok_or_else(|| invalid("解压总大小溢出"))?;
        if total_uncompressed > MAX_TOTAL_BYTES {
            return Err(invalid("解压总大小超过上限"));
        }
        entries.push(Entry { name, flags, method, crc, compressed, uncompressed, local_offset });
        cursor = next;
    }

    for entry in entries {
        if should_cancel() {
            return Err("组件安装已取消".to_string());
        }
        let mut header = [0u8; 30];
        file.seek(SeekFrom::Start(entry.local_offset)).map_err(|e| e.to_string())?;
        file.read_exact(&mut header).map_err(|e| e.to_string())?;
        if header[..4] != [0x50, 0x4b, 0x03, 0x04] {
            return Err(invalid("本地条目头无效"));
        }
        let local_flags = u16::from_le_bytes([header[6], header[7]]);
        let local_method = u16::from_le_bytes([header[8], header[9]]);
        let name_len = u16::from_le_bytes([header[26], header[27]]) as usize;
        let extra_len = u16::from_le_bytes([header[28], header[29]]) as usize;
        if local_flags != entry.flags || local_method != entry.method {
            return Err(invalid("本地条目头与中央目录不一致"));
        }
        let data_offset = entry.local_offset.checked_add(30)
            .and_then(|v| v.checked_add(name_len as u64))
            .and_then(|v| v.checked_add(extra_len as u64))
            .ok_or_else(|| invalid("本地条目偏移溢出"))?;
        if data_offset.checked_add(entry.compressed).map_or(true, |end| end > length) {
            return Err(invalid("条目数据越界"));
        }
        file.seek(SeekFrom::Start(data_offset)).map_err(|e| e.to_string())?;
        let mut compressed = vec![0u8; entry.compressed as usize];
        file.read_exact(&mut compressed).map_err(|e| e.to_string())?;

        let out_path = Path::new(destination).join(entry.name.replace('/', std::path::MAIN_SEPARATOR_STR));
        if let Some(parent) = out_path.parent() {
            fs::create_dir_all(parent).map_err(|e| format!("创建组件目录失败：{e}"))?;
        }
        let mut output = OpenOptions::new().write(true).create_new(true).open(&out_path)
            .map_err(|e| format!("创建组件文件失败：{e}"))?;
        let mut crc = Crc32::new();
        let mut produced = 0u64;
        {
            let mut sink = |chunk: &[u8]| -> Result<(), String> {
                if should_cancel() {
                    return Err("组件安装已取消".to_string());
                }
                produced = produced.checked_add(chunk.len() as u64).ok_or_else(|| invalid("输出大小溢出"))?;
                if produced > entry.uncompressed || produced > MAX_ENTRY_BYTES {
                    return Err(invalid("解压体积超过声明大小"));
                }
                crc.update(chunk);
                output.write_all(chunk).map_err(|e| format!("写入组件文件失败：{e}"))
            };
            match entry.method {
                0 => {
                    if compressed.len() as u64 != entry.uncompressed {
                        return Err(invalid("stored 条目大小不一致"));
                    }
                    sink(&compressed)?;
                }
                8 => inflate_raw(&compressed, &mut sink)?,
                _ => return Err(invalid("不支持的压缩方法")),
            }
        }
        output.sync_all().ok();
        if produced != entry.uncompressed {
            return Err(invalid("解压后大小与清单不一致"));
        }
        if crc.finish() != entry.crc {
            return Err(invalid("条目 CRC 校验失败"));
        }
    }
    Ok(())
}

struct BitReader<'a> {
    data: &'a [u8],
    position: usize,
    bit: u8,
}

impl<'a> BitReader<'a> {
    fn new(data: &'a [u8]) -> Self { Self { data, position: 0, bit: 0 } }

    fn bit(&mut self) -> Result<u32, String> {
        let byte = *self.data.get(self.position).ok_or_else(|| invalid("压缩数据提前结束"))?;
        let value = u32::from((byte >> self.bit) & 1);
        self.bit += 1;
        if self.bit == 8 {
            self.bit = 0;
            self.position += 1;
        }
        Ok(value)
    }

    fn bits(&mut self, count: u8) -> Result<u32, String> {
        let mut value = 0u32;
        for i in 0..count {
            value |= self.bit()? << i;
        }
        Ok(value)
    }

    fn align(&mut self) {
        if self.bit != 0 {
            self.bit = 0;
            self.position += 1;
        }
    }

    fn take_aligned(&mut self, len: usize) -> Result<&'a [u8], String> {
        let end = self.position.checked_add(len).ok_or_else(|| invalid("压缩数据长度溢出"))?;
        let slice = self.data.get(self.position..end).ok_or_else(|| invalid("压缩数据提前结束"))?;
        self.position = end;
        Ok(slice)
    }
}

struct Huffman {
    max_bits: usize,
    symbols: Vec<Vec<(u32, u16)>>,
}

impl Huffman {
    fn new(lengths: &[u8]) -> Result<Self, String> {
        let max_bits = lengths.iter().copied().max().unwrap_or(0) as usize;
        if max_bits == 0 || max_bits > 15 {
            return Err(invalid("霍夫曼码长无效"));
        }
        let mut counts = [0u32; 16];
        for &len in lengths {
            if len > 15 {
                return Err(invalid("霍夫曼码长超过上限"));
            }
            if len > 0 {
                counts[len as usize] += 1;
            }
        }
        let mut next = [0u32; 16];
        let mut code = 0u32;
        for bits in 1..=15 {
            code = (code + counts[bits - 1]) << 1;
            next[bits] = code;
        }
        if code + counts[15] > 1 << 15 {
            return Err(invalid("霍夫曼码表溢出"));
        }
        let mut symbols = vec![Vec::new(); max_bits + 1];
        for (symbol, &len) in lengths.iter().enumerate() {
            if len == 0 {
                continue;
            }
            let canonical = next[len as usize];
            next[len as usize] += 1;
            let reversed = canonical.reverse_bits() >> (32 - len);
            symbols[len as usize].push((reversed, symbol as u16));
        }
        Ok(Self { max_bits, symbols })
    }

    fn decode(&self, reader: &mut BitReader<'_>) -> Result<u16, String> {
        let mut code = 0u32;
        for bits in 1..=self.max_bits {
            code |= reader.bit()? << (bits - 1);
            if let Some((_, symbol)) = self.symbols[bits].iter().find(|(expected, _)| *expected == code) {
                return Ok(*symbol);
            }
        }
        Err(invalid("霍夫曼编码无法解析"))
    }
}

fn fixed_huffman() -> Result<(Huffman, Huffman), String> {
    let mut literal_lengths = [0u8; 288];
    for (symbol, len) in literal_lengths.iter_mut().enumerate() {
        *len = match symbol {
            0..=143 => 8,
            144..=255 => 9,
            256..=279 => 7,
            _ => 8,
        };
    }
    let distance_lengths = [5u8; 32];
    Ok((Huffman::new(&literal_lengths)?, Huffman::new(&distance_lengths)?))
}

fn dynamic_huffman(reader: &mut BitReader<'_>) -> Result<(Huffman, Huffman), String> {
    let literal_count = reader.bits(5)? as usize + 257;
    let distance_count = reader.bits(5)? as usize + 1;
    let code_count = reader.bits(4)? as usize + 4;
    if literal_count > 286 || distance_count > 30 || code_count > 19 {
        return Err(invalid("动态霍夫曼参数无效"));
    }
    const ORDER: [usize; 19] = [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];
    let mut code_lengths = [0u8; 19];
    for &index in ORDER.iter().take(code_count) {
        code_lengths[index] = reader.bits(3)? as u8;
    }
    let code_tree = Huffman::new(&code_lengths)?;
    let total = literal_count + distance_count;
    let mut lengths = Vec::with_capacity(total);
    while lengths.len() < total {
        let symbol = code_tree.decode(reader)?;
        match symbol {
            0..=15 => lengths.push(symbol as u8),
            16 => {
                let previous = *lengths.last().ok_or_else(|| invalid("重复码缺少前项"))?;
                let repeat = reader.bits(2)? as usize + 3;
                if lengths.len() + repeat > total {
                    return Err(invalid("重复码越界"));
                }
                lengths.extend(std::iter::repeat(previous).take(repeat));
            }
            17 => {
                let repeat = reader.bits(3)? as usize + 3;
                if lengths.len() + repeat > total {
                    return Err(invalid("零码越界"));
                }
                lengths.extend(std::iter::repeat(0).take(repeat));
            }
            18 => {
                let repeat = reader.bits(7)? as usize + 11;
                if lengths.len() + repeat > total {
                    return Err(invalid("长零码越界"));
                }
                lengths.extend(std::iter::repeat(0).take(repeat));
            }
            _ => return Err(invalid("码长符号无效")),
        }
    }
    if lengths.get(256).copied().unwrap_or(0) == 0 {
        return Err(invalid("动态霍夫曼缺少结束码"));
    }
    let literals = Huffman::new(&lengths[..literal_count])?;
    let distances = Huffman::new(&lengths[literal_count..])?;
    Ok((literals, distances))
}

fn inflate_raw(
    compressed: &[u8],
    sink: &mut dyn FnMut(&[u8]) -> Result<(), String>,
) -> Result<(), String> {
    const LENGTH_BASE: [u16; 29] = [
        3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31,
        35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258,
    ];
    const LENGTH_EXTRA: [u8; 29] = [
        0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2,
        3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0,
    ];
    const DIST_BASE: [u16; 30] = [
        1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193,
        257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577,
    ];
    const DIST_EXTRA: [u8; 30] = [
        0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6,
        7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13,
    ];

    let mut reader = BitReader::new(compressed);
    let mut history = [0u8; 32_768];
    let mut produced = 0u64;
    let mut chunk = Vec::with_capacity(32_768);
    loop {
        let last = reader.bit()? == 1;
        let block_type = reader.bits(2)?;
        if block_type == 3 {
            return Err(invalid("无效的 deflate 块类型"));
        }
        if block_type == 0 {
            reader.align();
            let header = reader.take_aligned(4)?;
            let len = u16::from_le_bytes([header[0], header[1]]);
            let nlen = u16::from_le_bytes([header[2], header[3]]);
            if len != !nlen {
                return Err(invalid("stored 块长度校验失败"));
            }
            let data = reader.take_aligned(len as usize)?;
            for byte in data {
                history[(produced % 32_768) as usize] = *byte;
                produced += 1;
                chunk.push(*byte);
                if chunk.len() == 32_768 {
                    sink(&chunk)?;
                    chunk.clear();
                }
            }
        } else {
            let (literals, distances) = if block_type == 1 {
                fixed_huffman()?
            } else {
                dynamic_huffman(&mut reader)?
            };
            loop {
                let symbol = literals.decode(&mut reader)?;
                match symbol {
                    0..=255 => {
                        let byte = symbol as u8;
                        history[(produced % 32_768) as usize] = byte;
                        produced += 1;
                        chunk.push(byte);
                    }
                    256 => break,
                    257..=285 => {
                        let index = (symbol - 257) as usize;
                        let length = usize::from(LENGTH_BASE[index])
                            + reader.bits(LENGTH_EXTRA[index])? as usize;
                        let dist_symbol = distances.decode(&mut reader)? as usize;
                        if dist_symbol >= 30 {
                            return Err(invalid("距离符号超出范围"));
                        }
                        let distance = usize::from(DIST_BASE[dist_symbol])
                            + reader.bits(DIST_EXTRA[dist_symbol])? as usize;
                        if distance == 0 || distance as u64 > produced {
                            return Err(invalid("回溯距离超出已解压数据"));
                        }
                        for _ in 0..length {
                            let index = ((produced - distance as u64) % 32_768) as usize;
                            let byte = history[index];
                            history[(produced % 32_768) as usize] = byte;
                            produced += 1;
                            chunk.push(byte);
                            if chunk.len() == 32_768 {
                                sink(&chunk)?;
                                chunk.clear();
                            }
                        }
                    }
                    _ => return Err(invalid("字面量符号超出范围")),
                }
                if chunk.len() >= 32_768 {
                    sink(&chunk)?;
                    chunk.clear();
                }
            }
        }
        if !chunk.is_empty() {
            sink(&chunk)?;
            chunk.clear();
        }
        if last {
            break;
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn entry_paths_reject_escape_and_devices() {
        assert!(validate_entry_name(b"src/plugin/__init__.py").is_ok());
        for bad in [
            b"../evil".as_slice(), b"a/../../evil", b"/absolute", b"C:/evil", b"a\\b",
            b"a//b", b"./a", b"CON", b"dir/NUL.txt", b"trailing./x", b"ads:stream",
            b"bad\x01name", b"",
        ] {
            assert!(validate_entry_name(bad).is_err(), "accepted {:?}", String::from_utf8_lossy(bad));
        }
    }

    #[test]
    fn extracts_stored_and_deflated_entries() {
        let root = std::env::temp_dir().join(format!("yomori-zip-test-{}", std::process::id()));
        let _ = fs::remove_dir_all(&root);
        fs::create_dir_all(&root).unwrap();
        let zip = root.join("fixture.zip");
        let payload = b"hello deflate";
        let compressed = [
            0xcb, 0x48, 0xcd, 0xc9, 0xc9, 0x57, 0x48, 0x49, 0x4d, 0xcb, 0x49, 0x2c, 0x49, 0x05, 0x00,
        ];
        let mut crc = Crc32::new();
        crc.update(payload);
        let crc = crc.finish();
        let name = b"src/demo/__init__.py";
        let mut bytes = Vec::new();
        bytes.extend_from_slice(&[0x50, 0x4b, 0x03, 0x04, 20, 0, 0, 0, 8, 0, 0, 0, 0, 0]);
        bytes.extend_from_slice(&crc.to_le_bytes());
        bytes.extend_from_slice(&(compressed.len() as u32).to_le_bytes());
        bytes.extend_from_slice(&(payload.len() as u32).to_le_bytes());
        bytes.extend_from_slice(&(name.len() as u16).to_le_bytes());
        bytes.extend_from_slice(&[0, 0]);
        bytes.extend_from_slice(name);
        bytes.extend_from_slice(&compressed);
        let central_offset = bytes.len() as u32;
        bytes.extend_from_slice(&[0x50, 0x4b, 0x01, 0x02, 20, 0, 20, 0, 0, 0, 8, 0, 0, 0, 0, 0]);
        bytes.extend_from_slice(&crc.to_le_bytes());
        bytes.extend_from_slice(&(compressed.len() as u32).to_le_bytes());
        bytes.extend_from_slice(&(payload.len() as u32).to_le_bytes());
        bytes.extend_from_slice(&(name.len() as u16).to_le_bytes());
        bytes.extend_from_slice(&[0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        bytes.extend_from_slice(name);
        let central_size = bytes.len() as u32 - central_offset;
        bytes.extend_from_slice(&[0x50, 0x4b, 0x05, 0x06, 0, 0, 0, 0, 1, 0, 1, 0]);
        bytes.extend_from_slice(&central_size.to_le_bytes());
        bytes.extend_from_slice(&central_offset.to_le_bytes());
        bytes.extend_from_slice(&[0, 0]);
        fs::write(&zip, &bytes).unwrap();
        let out = root.join("out");
        extract_zip(&zip, &out, &|| false).unwrap();
        assert_eq!(fs::read(out.join("src/demo/__init__.py")).unwrap(), payload);
        assert!(extract_zip(&zip, &out, &|| false).is_err());
        let cancelled = root.join("cancelled");
        assert!(extract_zip(&zip, &cancelled, &|| true).is_err());
        let _ = fs::remove_dir_all(root);
    }
}

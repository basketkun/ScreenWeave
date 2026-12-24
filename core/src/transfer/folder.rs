//! Directory metadata uses the same relative-name convention as LocalSend.
//! Only the selected root names and totals are advertised. Descendant names
//! follow on the file stream after approval. No archive or file-content cache.
use super::{localsend::FileDto, safe_name, PreparedFiles};
use crate::model::Folder;
use anyhow::{ensure, Context, Result};
use std::{
    fs,
    path::{Path, PathBuf},
    sync::Weak,
    time::SystemTime,
};
use walkdir::WalkDir;

// Bound metadata per request, independently of the 128 top-level selections.
// A single path is a UTF-8 sequence of individually portable components.
pub(super) const ENTRY_LIMIT: u64 = 100_000;
const NAME_BUDGET: usize = 32 * 1024 * 1024;
const PATH_LIMIT: usize = 4096;
const DEPTH_LIMIT: usize = 128;

#[derive(Debug)]
pub(super) struct Entry {
    pub name: String,
    // Directory markers preserve empty subtrees. Some(0) is an empty file.
    pub size: Option<u64>,
    pub modified: Option<SystemTime>,
}
impl Entry {
    pub(super) fn from_descriptor(dto: FileDto, expected_id: u64) -> Result<Self> {
        ensure!(dto.id == expected_id.to_string(), "文件编号与清单不符");
        let size = match dto.file_type.as_str() {
            "inode/directory" if dto.size == 0 => None,
            "application/octet-stream" => Some(dto.size),
            _ => anyhow::bail!("文件类型与清单不符"),
        };
        Ok(Self {
            name: dto.file_name,
            size,
            modified: dto.metadata.and_then(|m| m.modified_time()),
        })
    }
    pub fn relative(&self) -> Result<&Path> {
        ensure!(
            !self.name.is_empty()
                && self.name.len() <= PATH_LIMIT
                && self.name.split('/').take(DEPTH_LIMIT + 1).count() <= DEPTH_LIMIT
                && self.name.split('/').all(safe_name),
            "文件夹内有不支持的路径"
        );
        Ok(Path::new(&self.name))
    }
}

pub(super) fn regular(meta: &fs::Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_REPARSE_POINT;
        if meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
            return false;
        }
    }
    !meta.is_symlink() && (meta.is_file() || meta.is_dir())
}
pub(super) fn scan(mut files: PreparedFiles, alive: Weak<()>) -> Result<PreparedFiles> {
    let mut remaining = ENTRY_LIMIT;
    let mut names_left = NAME_BUDGET;
    for (item, src) in files.items.iter_mut().zip(&mut files.local) {
        let Some(counts) = &mut item.folder else {
            continue;
        };
        let mut entries = Vec::new();
        // WalkDir emits parents before children and limits open directory handles.
        for child in WalkDir::new(&src.path)
            .follow_root_links(false)
            .follow_links(false)
            .min_depth(1)
        {
            ensure!(alive.strong_count() != 0, "已取消");
            remaining = remaining
                .checked_sub(1)
                .context("文件夹内容超过 10 万项，请分批发送")?;
            let child = child.context("无法读取文件夹中的某一项，请检查读取权限")?;
            let meta = child.metadata().context("无法读取文件夹内的项目")?;
            let path = child.path().strip_prefix(&src.path)?;
            let name = path.to_str().context("文件夹内有无法识别的文件名")?;
            #[cfg(windows)]
            let name = name.replace('\\', "/");
            #[cfg(not(windows))]
            let name = name.to_owned();
            names_left = names_left
                .checked_sub(name.len())
                .context("文件夹清单过大，请分批发送")?;
            ensure!(
                regular(&meta),
                "文件夹含链接、重解析点或特殊文件，无法完整发送"
            );
            let entry = Entry {
                name,
                size: meta.is_file().then_some(meta.len()),
                modified: Some(meta.modified()?),
            };
            entry.relative()?;
            counts.add(entry.size)?;
            item.size = item
                .size
                .checked_add(entry.size.unwrap_or_default())
                .context("文件夹大小无效")?;
            entries.push(entry);
        }
        let now = fs::symlink_metadata(&src.path)?;
        ensure!(
            regular(&now) && now.is_dir() && now.modified()? == src.mtime,
            "文件夹已变化，请重新发送"
        );
        src.tree = entries.into();
    }
    Ok(files)
}

impl Folder {
    pub(super) fn len(&self) -> u64 {
        self.files as u64 + self.folders as u64
    }
    pub(super) fn add(&mut self, size: Option<u64>) -> Result<()> {
        let count = if size.is_some() {
            &mut self.files
        } else {
            &mut self.folders
        };
        *count = count.checked_add(1).context("文件夹项目过多")?;
        Ok(())
    }
}

// Keep a stack of created directories. Every entry must be a direct child
// of a directory created in this private tree, in the advertised traversal.
// Never follow a path supplied by the peer into an existing destination.
pub(super) struct Receiver {
    parents: Vec<PathBuf>,
    expected: Folder,
    left: u64,
    names_left: usize,
}
impl Receiver {
    pub fn new(expected: &Folder, size: u64) -> Self {
        Self {
            parents: vec![PathBuf::new()],
            expected: expected.clone(),
            left: size,
            names_left: NAME_BUDGET,
        }
    }
    pub fn next(&mut self, entry: &Entry) -> Result<PathBuf> {
        let path = entry.relative()?;
        self.names_left = self
            .names_left
            .checked_sub(entry.name.len())
            .context("文件夹清单过大")?;
        let parent = path.parent().context("无效相对路径")?;
        while self.parents.last().is_some_and(|p| p != parent) {
            self.parents.pop();
        }
        ensure!(!self.parents.is_empty(), "文件夹层级与清单不一致");
        if let Some(size) = entry.size {
            self.expected.files = self
                .expected
                .files
                .checked_sub(1)
                .context("文件数超出清单")?;
            self.left = self.left.checked_sub(size).context("文件大小超出清单")?;
        } else {
            self.expected.folders = self
                .expected
                .folders
                .checked_sub(1)
                .context("目录数超出清单")?;
            self.parents.push(path.to_owned());
        }
        Ok(path.to_owned())
    }
    pub fn finish(self) -> Result<()> {
        ensure!(
            self.left == 0 && self.expected.len() == 0,
            "文件夹内容与清单不符"
        );
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn entry(name: &str, size: Option<u64>) -> Entry {
        Entry {
            name: name.to_owned(),
            size,
            modified: None,
        }
    }
    #[test]
    fn descriptor_cannot_reorder_files_or_disguise_directory_content() {
        let doc = |kind: &str, size: u64| FileDto {
            id: "5".into(),
            file_name: "资料".into(),
            file_type: kind.into(),
            size,
            preview: None,
            sha256: None,
            metadata: None,
        };
        assert!(Entry::from_descriptor(doc("inode/directory", 0), 4).is_err());
        assert!(Entry::from_descriptor(doc("inode/directory", 3), 5).is_err());
        assert!(Entry::from_descriptor(doc("inode/symlink", 0), 5).is_err());
        let dir = Entry::from_descriptor(doc("inode/directory", 0), 5).unwrap();
        let file = Entry::from_descriptor(doc("application/octet-stream", 0), 5).unwrap();
        assert_eq!(dir.size, None);
        assert_eq!(file.size, Some(0));
    }

    #[test]
    fn relative_paths_counts_and_parent_boundaries() {
        for name in [
            "",
            "/absolute",
            "../outside",
            "a/../../x",
            "a//file",
            "a/./b",
            "C:/x",
            r"..\file",
            r"\\server\share",
            "CON",
            "b:stream",
            "trailing.",
            "NUL.txt",
            "a/\u{202e}exe",
        ] {
            assert!(entry(name, Some(1)).relative().is_err(), "{name}");
        }
        let plan = Folder {
            folders: 1,
            files: 2,
        };
        let mut good = Receiver::new(&plan, 4);
        good.next(&entry("空格 资料", None)).unwrap();
        good.next(&entry("空格 资料/a.txt", Some(4))).unwrap();
        good.next(&entry("empty", Some(0))).unwrap();
        good.finish().unwrap();
        assert!(Receiver::new(&plan, 4)
            .next(&entry("unknown/child", Some(2)))
            .is_err());
        assert!(Receiver::new(&plan, 4)
            .next(&entry("file", Some(5)))
            .is_err());
        assert!(Receiver::new(&plan, 4).finish().is_err());
    }
}

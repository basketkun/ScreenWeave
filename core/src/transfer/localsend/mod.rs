//! File models and bounded I/O adapted from LocalSend (Apache-2.0, see LICENSE).
//! https://github.com/localsend/localsend/tree/c9c3e3fc01fbf96a835838b067a30f51787344bc/packages/core/src
//! Sources: model/transfer.rs and http/server/common/save.rs. util/filename.rs
//! is included unchanged, with its upstream tests.
//!
//! Changes: operate on verified handles, join producers with their consumers
//! instead of detaching workers, and propagate errors to the same QUIC job.
//! No paths are logged. Keep the original modification time when available.
//! The transport, pairing and no-replace commit are owned by ScreenWeave.

use anyhow::{ensure, Context, Result};
use bytes::Bytes;
use serde::{Deserialize, Serialize};
use std::time::SystemTime;
use time::{format_description::well_known::Rfc3339, OffsetDateTime};
use tokio::sync::mpsc;

#[allow(dead_code)]
#[rustfmt::skip]
pub(super) mod filename;

// Keep a single read ahead. The watcher still checks stalled streams, and
// the desktop flow-control window is 128 KiB. Avoid a 512 KiB allocation for
// every small document, and never preallocate a buffer for an empty file.
pub(super) const FILE_CHANNEL_CAPACITY: usize = 1;
const READ_BUFFER_SIZE: usize = 128 * 1024;
pub(super) const UPLOAD_CHANNEL_CAPACITY: usize = 2;
const WRITE_BUFFER_SIZE: usize = 128 * 1024;

fn buffer_size(expected: u64, max: usize) -> usize {
    expected.min(max as u64) as usize
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FileDto {
    pub id: String,
    pub file_name: String,
    pub size: u64,
    pub file_type: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub sha256: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub preview: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub metadata: Option<FileMetadata>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct FileMetadata {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub modified: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub accessed: Option<String>,
}

impl FileMetadata {
    pub(super) fn modified_time(&self) -> Option<SystemTime> {
        OffsetDateTime::parse(self.modified.as_deref()?, &Rfc3339)
            .ok()
            .map(Into::into)
    }

    pub(super) fn modified_only(value: SystemTime) -> Option<Self> {
        // Filesystems can represent dates outside RFC 3339's bounds.
        let nanos = match value.duration_since(SystemTime::UNIX_EPOCH) {
            Ok(d) => d.as_nanos() as i128,
            Err(e) => -(e.duration().as_nanos() as i128),
        };
        let date = OffsetDateTime::from_unix_timestamp_nanos(nanos).ok()?;
        Some(Self {
            modified: Some(date.format(&Rfc3339).ok()?),
            accessed: None,
        })
    }
}

pub(super) async fn read_file_into_sender(
    file: &mut tokio::fs::File,
    expected: u64,
    tx: mpsc::Sender<Bytes>,
) -> Result<()> {
    use tokio::io::AsyncReadExt;
    let mut remaining = expected;
    while remaining > 0 {
        // Wait for a queue slot *before* allocating or reading a chunk.
        let Ok(slot) = tx.reserve().await else {
            return Ok(());
        };
        let n = buffer_size(remaining, READ_BUFFER_SIZE);
        let mut buffer = vec![0; n];
        file.read_exact(&mut buffer)
            .await
            .context("来源文件读取不完整")?;
        slot.send(Bytes::from(buffer));
        remaining -= n as u64;
    }
    // Even a zero-byte or non-seekable source may have changed after the
    // manifest was prepared. Check EOF with a single byte.
    ensure!(file.read(&mut [0u8; 1]).await? == 0, "来源文件已变大");
    Ok(())
}

pub(super) async fn write_file_from_receiver(
    file: tokio::fs::File,
    expected_size: u64,
    mut rx: mpsc::Receiver<Bytes>,
    modified: Option<SystemTime>,
) -> Result<()> {
    use tokio::io::AsyncWriteExt;
    let mut file =
        tokio::io::BufWriter::with_capacity(buffer_size(expected_size, WRITE_BUFFER_SIZE), file);
    let mut written = 0u64;
    while let Some(chunk) = rx.recv().await {
        ensure!(
            chunk.len() as u64 <= expected_size - written,
            "数据超出声明长度"
        );
        written += chunk.len() as u64;
        file.write_all(&chunk).await?;
    }
    file.flush().await?;
    let file = file.into_inner();
    ensure!(written == expected_size, "文件接收不完整");
    // The handle was opened exclusively. No pre-existing tail can remain.
    file.sync_data().await?;
    if let Some(modified) = modified {
        let times = std::fs::FileTimes::new().set_modified(modified);
        let file = file.into_std().await;
        let _ = tokio::task::spawn_blocking(move || file.set_times(times)).await;
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn metadata_follows_localsend_names_and_preserves_modification_time() {
        let date = SystemTime::UNIX_EPOCH + std::time::Duration::from_millis(1_609_459_200_125);
        let dto = FileDto {
            id: "3".into(),
            file_name: "子目录/空文件".into(),
            size: 0,
            file_type: "application/octet-stream".into(),
            sha256: None,
            preview: None,
            metadata: FileMetadata::modified_only(date),
        };
        let v = serde_json::to_value(&dto).unwrap();
        assert_eq!(v["fileName"], "子目录/空文件");
        assert_eq!(v["metadata"]["modified"], "2021-01-01T00:00:00.125Z");
        assert!(v.get("preview").is_none() && v.get("sha256").is_none());
        assert_eq!(dto.metadata.unwrap().modified_time(), Some(date));
    }

    #[tokio::test]
    async fn short_or_overlong_stream_cannot_report_success() {
        let d = tempfile::tempdir().unwrap();
        for (i, n) in [2u64, 4].into_iter().enumerate() {
            let target = d.path().join(i.to_string());
            let file = tokio::fs::File::create(&target).await.unwrap();
            let (tx, rx) = mpsc::channel(1);
            tx.send(Bytes::from_static(b"abc")).await.unwrap();
            drop(tx);
            assert!(write_file_from_receiver(file, n, rx, None).await.is_err());
            assert!(std::fs::metadata(target).unwrap().len() <= n);
        }
    }
}

#[cfg(test)]
mod buffers {
    use super::*;

    #[test]
    fn read_ahead_is_bounded_by_the_file_and_one_chunk() {
        assert_eq!(buffer_size(0, WRITE_BUFFER_SIZE), 0);
        assert_eq!(buffer_size(3, READ_BUFFER_SIZE), 3);
        assert_eq!(buffer_size(u64::MAX, READ_BUFFER_SIZE), 128 * 1024);
        const { assert!(FILE_CHANNEL_CAPACITY * READ_BUFFER_SIZE <= 128 * 1024) };
        const {
            assert!(UPLOAD_CHANNEL_CAPACITY * super::super::CHUNK + WRITE_BUFFER_SIZE <= 256 * 1024)
        };
    }
}

//! Where a decoder gets its encoded bytes from.

use std::fmt;
use std::fs::File;
use std::io::Cursor;
use std::path::Path;
use std::sync::Arc;

use symphonia::core::io::MediaSource;

use crate::error::{AudioError, Result};

/// Encoded audio to open: a file by path, or bytes already in memory (an app asset,
/// a download). Cloning is cheap - the bytes are shared, so a jump's spare lane
/// reopens the same buffer instead of copying it.
#[derive(Clone)]
pub enum Media {
    File(String),
    Memory {
        bytes: Arc<[u8]>,
        /// Extension like `"mp3"`, only a nudge for the probe - it sniffs the content anyway.
        hint: Option<String>,
    },
}

impl Media {
    pub fn memory(bytes: impl Into<Arc<[u8]>>, hint: Option<&str>) -> Self {
        Media::Memory {
            bytes: bytes.into(),
            hint: hint.map(str::to_owned),
        }
    }

    pub(crate) fn source(&self) -> Result<Box<dyn MediaSource>> {
        match self {
            Media::File(path) => match File::open(path) {
                Ok(file) => Ok(Box::new(file)),
                Err(e) => Err(AudioError::DecoderOpen(format!("{path}: {e}"))),
            },
            Media::Memory { bytes, .. } => Ok(Box::new(Cursor::new(Arc::clone(bytes)))),
        }
    }

    pub(crate) fn extension(&self) -> Option<&str> {
        match self {
            Media::File(path) => Path::new(path).extension().and_then(|e| e.to_str()),
            Media::Memory { hint, .. } => hint.as_deref(),
        }
    }
}

impl From<&str> for Media {
    fn from(path: &str) -> Self {
        Media::File(path.to_owned())
    }
}

impl fmt::Display for Media {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Media::File(path) => f.write_str(path),
            Media::Memory { bytes, .. } => write!(f, "<memory, {} bytes>", bytes.len()),
        }
    }
}

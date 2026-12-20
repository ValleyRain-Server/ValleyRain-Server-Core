//! 精简版 Textm：图片预览已移除，仅保留界面兼容用的最小类型。

use std::path::{Path, PathBuf};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ImageKind {
    Png,
    Jpeg,
    Gif,
    Bmp,
}

impl ImageKind {
    pub fn from_path(path: &Path) -> Option<ImageKind> {
        match path.extension()?.to_string_lossy().to_lowercase().as_str() {
            "png" => Some(ImageKind::Png),
            "jpg" | "jpeg" => Some(ImageKind::Jpeg),
            "gif" => Some(ImageKind::Gif),
            "bmp" => Some(ImageKind::Bmp),
            _ => None,
        }
    }
}

#[derive(Clone, Debug)]
pub struct Image {
    pub path: PathBuf,
    pub width: usize,
    pub height: usize,
    pub pixels: Vec<u8>,
}

impl Image {
    pub fn load(_path: &Path, _kind: ImageKind) -> Result<Image, String> {
        Err("精简版 Textm 未包含图片预览".into())
    }
}

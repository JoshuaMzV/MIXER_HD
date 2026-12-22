use serde::{Deserialize, Serialize};
use std::fs;
use std::path::PathBuf;

#[derive(Clone, Serialize, Deserialize)]
pub struct LayerConfig {
    pub id: String,
    pub kind: String, // "monitor" | "window" | "image" | "color" | "text"
    pub source: String,
    pub x: f32,
    pub y: f32,
    pub w: f32,
    pub h: f32,
    #[serde(default)]
    pub crop_l: f32,
    #[serde(default)]
    pub crop_r: f32,
    #[serde(default)]
    pub crop_t: f32,
    #[serde(default)]
    pub crop_b: f32,
    #[serde(default = "default_opacity")]
    pub opacity: f32,
    #[serde(default)]
    pub z: i32,
    #[serde(default = "default_true")]
    pub visible: bool,
}

fn default_opacity() -> f32 {
    1.0
}
fn default_true() -> bool {
    true
}

#[derive(Clone, Serialize, Deserialize)]
pub struct SceneConfig {
    pub name: String,
    pub layers: Vec<LayerConfig>,
}

#[derive(Clone, Serialize, Deserialize)]
pub struct ScenesFile {
    pub version: u32,
    pub active_scene: String,
    pub scenes: Vec<SceneConfig>,
}

impl Default for ScenesFile {
    fn default() -> Self {
        Self {
            version: 1,
            active_scene: "Escena A".to_string(),
            scenes: vec![SceneConfig {
                name: "Escena A".to_string(),
                layers: vec![LayerConfig {
                    id: "mon0".to_string(),
                    kind: "monitor".to_string(),
                    source: "0".to_string(),
                    x: 0.0,
                    y: 0.0,
                    w: 1920.0,
                    h: 1080.0,
                    crop_l: 0.0,
                    crop_r: 0.0,
                    crop_t: 0.0,
                    crop_b: 0.0,
                    opacity: 1.0,
                    z: 0,
                    visible: true,
                }],
            }],
        }
    }
}

pub fn scenes_path() -> PathBuf {
    let base = std::env::var("APPDATA")
        .map(PathBuf::from)
        .unwrap_or_else(|_| PathBuf::from("."));
    let dir = base.join("AudioHD");
    let _ = fs::create_dir_all(&dir);
    dir.join("studio_scenes.json")
}

pub fn load_scenes() -> ScenesFile {
    let p = scenes_path();
    if let Ok(text) = fs::read_to_string(&p) {
        if let Ok(sf) = serde_json::from_str::<ScenesFile>(&text) {
            return sf;
        }
    }
    ScenesFile::default()
}

pub fn save_scenes(sf: &ScenesFile) {
    let p = scenes_path();
    if let Ok(json) = serde_json::to_string_pretty(sf) {
        let _ = fs::write(p, json);
    }
}

use std::collections::VecDeque;
use std::ffi::c_void;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::Duration;

use wasapi::{
    initialize_mta, DeviceCollection, Direction, SampleType, ShareMode, WaveFormat,
};
use windows::Win32::Foundation::{CloseHandle, HANDLE, INVALID_HANDLE_VALUE};
use windows::Win32::Storage::FileSystem::{WriteFile, PIPE_ACCESS_OUTBOUND};
use windows::Win32::System::Pipes::{
    ConnectNamedPipe, CreateNamedPipeW, DisconnectNamedPipe, PIPE_TYPE_BYTE, PIPE_WAIT,
};

pub const AUDIO_PIPE_NAME: &str = r"\\.\pipe\audiohd_clips_audio";
const SAMPLE_RATE: usize = 48000;
const CHANNELS: usize = 2;
const BLOCK_FRAMES: usize = 480; // 10 ms at 48 kHz

#[derive(Clone)]
pub struct AudioCaptureConfig {
    pub game_audio_device: String,
    pub mic_audio_device: String,
    pub game_volume: f32,
    pub mic_volume: f32,
}

pub struct AudioMixerHandle {
    stop: Arc<AtomicBool>,
    threads: Vec<JoinHandle<()>>,
}

impl AudioMixerHandle {
    pub fn start(
        cfg: AudioCaptureConfig,
        error_slot: Arc<Mutex<Option<String>>>,
    ) -> Self {
        let stop = Arc::new(AtomicBool::new(false));
        let game_ring = Arc::new(Mutex::new(VecDeque::<f32>::with_capacity(SAMPLE_RATE * CHANNELS)));
        let mic_ring = Arc::new(Mutex::new(VecDeque::<f32>::with_capacity(SAMPLE_RATE * CHANNELS)));

        let mut threads = Vec::new();

        // 1. WASAPI Loopback thread (playback device -> capture)
        {
            let stop_c = stop.clone();
            let ring_c = game_ring.clone();
            let err_c = error_slot.clone();
            let dev_name = cfg.game_audio_device.clone();
            threads.push(thread::spawn(move || {
                run_wasapi_capture(
                    true,
                    &dev_name,
                    stop_c,
                    ring_c,
                    err_c,
                );
            }));
        }

        // 2. WASAPI Mic thread (if configured)
        if !cfg.mic_audio_device.trim().is_empty() {
            let stop_c = stop.clone();
            let ring_c = mic_ring.clone();
            let err_c = error_slot.clone();
            let dev_name = cfg.mic_audio_device.clone();
            threads.push(thread::spawn(move || {
                run_wasapi_capture(
                    false,
                    &dev_name,
                    stop_c,
                    ring_c,
                    err_c,
                );
            }));
        }

        // 3. Mixer + Named Pipe writer thread
        {
            let stop_c = stop.clone();
            let game_vol = cfg.game_volume;
            let mic_vol = cfg.mic_volume;
            threads.push(thread::spawn(move || {
                run_pipe_mixer(stop_c, game_ring, mic_ring, game_vol, mic_vol);
            }));
        }

        Self { stop, threads }
    }

    pub fn stop(&mut self) {
        self.stop.store(true, Ordering::Relaxed);
        for h in self.threads.drain(..) {
            let _ = h.join();
        }
    }
}

impl Drop for AudioMixerHandle {
    fn drop(&mut self) {
        self.stop();
    }
}

fn set_audio_error(slot: &Arc<Mutex<Option<String>>>, msg: String) {
    if let Ok(mut guard) = slot.lock() {
        *guard = Some(msg);
    }
}

fn find_device(is_loopback: bool, name: &str) -> Result<wasapi::Device, String> {
    let dir = if is_loopback {
        Direction::Render
    } else {
        Direction::Capture
    };
    let trimmed = name.trim();
    if trimmed.is_empty() {
        return wasapi::get_default_device(&dir)
            .map_err(|e| format!("No se pudo abrir dispositivo por defecto: {e}"));
    }

    let collection = DeviceCollection::new(&dir)
        .map_err(|e| format!("Error enumerando dispositivos WASAPI: {e}"))?;
    let count = collection.get_nbr_devices().unwrap_or(0);
    for i in 0..count {
        if let Ok(dev) = collection.get_device_at_index(i) {
            if let Ok(friendly) = dev.get_friendlyname() {
                if friendly.eq_ignore_ascii_case(trimmed) || friendly.contains(trimmed) {
                    return Ok(dev);
                }
            }
        }
    }

    Err(format!(
        "Dispositivo {} no encontrado: '{}'",
        if is_loopback { "de salida (loopback)" } else { "de micrófono" },
        trimmed
    ))
}

fn run_wasapi_capture(
    is_loopback: bool,
    device_name: &str,
    stop: Arc<AtomicBool>,
    ring: Arc<Mutex<VecDeque<f32>>>,
    error_slot: Arc<Mutex<Option<String>>>,
) {
    let _ = initialize_mta();

    let device = match find_device(is_loopback, device_name) {
        Ok(d) => d,
        Err(e) => {
            set_audio_error(&error_slot, e);
            return;
        }
    };

    let mut audio_client = match device.get_iaudioclient() {
        Ok(c) => c,
        Err(e) => {
            set_audio_error(
                &error_slot,
                format!("Error IAudioClient ({}): {e}", device_name),
            );
            return;
        }
    };

    let desired_format = WaveFormat::new(32, 32, &SampleType::Float, SAMPLE_RATE, CHANNELS, None);
    let (_def_time, min_time) = audio_client.get_periods().unwrap_or((100_000, 100_000));
    let buffer_duration = min_time.max(100_000); // >= 10 ms

    if let Err(e) = audio_client.initialize_client(
        &desired_format,
        buffer_duration,
        &Direction::Capture,
        &ShareMode::Shared,
        true, // autoconvert to 48kHz stereo f32
    ) {
        set_audio_error(
            &error_slot,
            format!("Error inicializando WASAPI ({}): {e}", device_name),
        );
        return;
    }

    let capture_client = match audio_client.get_audiocaptureclient() {
        Ok(c) => c,
        Err(e) => {
            set_audio_error(
                &error_slot,
                format!("Error AudioCaptureClient ({}): {e}", device_name),
            );
            return;
        }
    };

    if let Err(e) = audio_client.start_stream() {
        set_audio_error(
            &error_slot,
            format!("Error iniciando stream WASAPI ({}): {e}", device_name),
        );
        return;
    }

    let max_ring_samples = SAMPLE_RATE * CHANNELS / 2; // 500 ms max buffered
    let mut byte_buf: Vec<u8> = Vec::with_capacity(SAMPLE_RATE * CHANNELS * 4 / 10);

    while !stop.load(Ordering::Relaxed) {
        match capture_client.get_next_nbr_frames() {
            Ok(Some(frames)) if frames > 0 => {
                byte_buf.clear();
                match capture_client.read_from_device_to_deque(&mut VecDeque::new()) {
                    _ => {}
                }
                let bytes_needed = frames as usize * CHANNELS * 4;
                byte_buf.resize(bytes_needed, 0);
                match capture_client.read_from_device(&mut byte_buf) {
                    Ok((_read_frames, _flags)) => {
                        if let Ok(mut q) = ring.lock() {
                            for chunk in byte_buf.chunks_exact(4) {
                                let s = f32::from_le_bytes([chunk[0], chunk[1], chunk[2], chunk[3]]);
                                q.push_back(s);
                            }
                            while q.len() > max_ring_samples {
                                q.pop_front();
                            }
                        }
                    }
                    Err(e) => {
                        set_audio_error(
                            &error_slot,
                            format!("Dispositivo desconectado o error de lectura ({}): {e}", device_name),
                        );
                        break;
                    }
                }
            }
            Ok(_) => {
                thread::sleep(Duration::from_millis(4));
            }
            Err(e) => {
                set_audio_error(
                    &error_slot,
                    format!("Error WASAPI en ({}): {e}", device_name),
                );
                break;
            }
        }
    }

    let _ = audio_client.stop_stream();
}

fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn run_pipe_mixer(
    stop: Arc<AtomicBool>,
    game_ring: Arc<Mutex<VecDeque<f32>>>,
    mic_ring: Arc<Mutex<VecDeque<f32>>>,
    game_vol: f32,
    mic_vol: f32,
) {
    let wide = to_wide(AUDIO_PIPE_NAME);
    let pipe: HANDLE = unsafe {
        CreateNamedPipeW(
            windows::core::PCWSTR(wide.as_ptr()),
            PIPE_ACCESS_OUTBOUND,
            PIPE_TYPE_BYTE | PIPE_WAIT,
            1,
            65536,
            0,
            0,
            None,
        )
    };
    if pipe == INVALID_HANDLE_VALUE || pipe.0.is_null() {
        return;
    }

    // Wait for ffmpeg to connect
    let connected = unsafe { ConnectNamedPipe(pipe, None) };
    if connected.is_err() {
        // ERROR_PIPE_CONNECTED is still fine, but if stop is set, exit
        if stop.load(Ordering::Relaxed) {
            unsafe {
                let _ = CloseHandle(pipe);
            }
            return;
        }
    }

    let block_samples = BLOCK_FRAMES * CHANNELS;
    let mut pcm_bytes = vec![0u8; block_samples * 2];

    while !stop.load(Ordering::Relaxed) {
        let mut game_avail = 0usize;
        if let Ok(q) = game_ring.lock() {
            game_avail = q.len();
        }
        let mut mic_avail = 0usize;
        if let Ok(q) = mic_ring.lock() {
            mic_avail = q.len();
        }

        // Pull 10 ms block (or silence if not yet filled)
        for i in 0..block_samples {
            let g = if game_avail > 0 {
                game_ring
                    .lock()
                    .ok()
                    .and_then(|mut q| q.pop_front())
                    .unwrap_or(0.0)
            } else {
                0.0
            };
            let m = if mic_avail > 0 {
                mic_ring
                    .lock()
                    .ok()
                    .and_then(|mut q| q.pop_front())
                    .unwrap_or(0.0)
            } else {
                0.0
            };

            let mixed = (g * game_vol + m * mic_vol).clamp(-1.0, 1.0);
            let s16 = (mixed * 32767.0) as i16;
            let b = s16.to_le_bytes();
            pcm_bytes[i * 2] = b[0];
            pcm_bytes[i * 2 + 1] = b[1];
        }

        let mut written = 0u32;
        let ok = unsafe {
            WriteFile(
                pipe,
                Some(&pcm_bytes),
                Some(&mut written),
                None,
            )
        };
        if ok.is_err() {
            break;
        }

        thread::sleep(Duration::from_millis(10));
    }

    unsafe {
        let _ = DisconnectNamedPipe(pipe);
        let _ = CloseHandle(pipe);
    }
}

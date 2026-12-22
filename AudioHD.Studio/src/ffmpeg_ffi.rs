#![allow(non_camel_case_types, non_snake_case, dead_code)]
use std::ffi::{c_char, c_int, c_void};

pub const AV_HWDEVICE_TYPE_D3D11VA: c_int = 7;
pub const AV_PIX_FMT_NV12: c_int = 23;
pub const AV_PIX_FMT_D3D11: c_int = 172;
pub const AVIO_FLAG_WRITE: c_int = 2;
pub const AVERROR_EAGAIN: c_int = -11;
pub const AVERROR_EOF: c_int = -541478725;

#[repr(C)]
pub struct AVRational {
    pub num: c_int,
    pub den: c_int,
}

#[repr(C)]
pub struct AVBufferRef {
    pub buffer: *mut c_void,
    pub data: *mut u8,
    pub size: usize,
}

#[repr(C)]
pub struct AVHWDeviceContext {
    pub av_class: *const c_void,
    pub free: *const c_void,
    pub type_: c_int,
    pub hwctx: *mut c_void,
}

#[repr(C)]
pub struct AVD3D11VADeviceContext {
    pub device: *mut c_void,
    pub device_context: *mut c_void,
    pub video_device: *mut c_void,
    pub video_context: *mut c_void,
    pub lock: *const c_void,
    pub unlock: *const c_void,
    pub lock_ctx: *mut c_void,
}

#[repr(C)]
pub struct AVHWFramesContext {
    pub av_class: *const c_void,
    pub free: *const c_void,
    pub device_ref: *mut AVBufferRef,
    pub device_ctx: *mut AVHWDeviceContext,
    pub hwctx: *mut c_void,
    pub user_opaque: *mut c_void,
    pub pool: *mut c_void,
    pub initial_pool_size: c_int,
    pub format: c_int,
    pub sw_format: c_int,
    pub width: c_int,
    pub height: c_int,
}

#[repr(C)]
pub struct AVD3D11VAFramesContext {
    pub texture: *mut c_void,
    pub BindFlags: u32,
    pub MiscFlags: u32,
}

extern "C" {
    pub fn av_hwdevice_ctx_alloc(type_: c_int) -> *mut AVBufferRef;
    pub fn av_hwdevice_ctx_init(ref_: *mut AVBufferRef) -> c_int;
    pub fn av_hwframe_ctx_alloc(device_ctx: *mut AVBufferRef) -> *mut AVBufferRef;
    pub fn av_hwframe_ctx_init(ref_: *mut AVBufferRef) -> c_int;
    pub fn av_hwframe_get_buffer(hwframe_ctx: *mut AVBufferRef, frame: *mut c_void, flags: c_int) -> c_int;
    pub fn av_buffer_ref(buf: *mut AVBufferRef) -> *mut AVBufferRef;
    pub fn av_buffer_unref(buf: *mut *mut AVBufferRef);

    pub fn av_frame_alloc() -> *mut c_void;
    pub fn av_frame_free(frame: *mut *mut c_void);
    pub fn av_frame_unref(frame: *mut c_void);

    pub fn av_packet_alloc() -> *mut c_void;
    pub fn av_packet_free(pkt: *mut *mut c_void);
    pub fn av_packet_unref(pkt: *mut c_void);
    pub fn av_packet_rescale_ts(pkt: *mut c_void, tb_src: AVRational, tb_dst: AVRational);

    pub fn avcodec_find_encoder_by_name(name: *const c_char) -> *const c_void;
    pub fn avcodec_alloc_context3(codec: *const c_void) -> *mut c_void;
    pub fn avcodec_free_context(avctx: *mut *mut c_void);
    pub fn avcodec_open2(avctx: *mut c_void, codec: *const c_void, options: *mut *mut c_void) -> c_int;
    pub fn avcodec_send_frame(avctx: *mut c_void, frame: *const c_void) -> c_int;
    pub fn avcodec_receive_packet(avctx: *mut c_void, avpkt: *mut c_void) -> c_int;
    pub fn avcodec_parameters_from_context(par: *mut c_void, codec: *const c_void) -> c_int;

    pub fn av_opt_set(obj: *mut c_void, name: *const c_char, val: *const c_char, search_flags: c_int) -> c_int;
    pub fn av_dict_set(pm: *mut *mut c_void, key: *const c_char, value: *const c_char, flags: c_int) -> c_int;
    pub fn av_dict_free(m: *mut *mut c_void);

    pub fn avformat_alloc_output_context2(ctx: *mut *mut c_void, oformat: *const c_void, format_name: *const c_char, filename: *const c_char) -> c_int;
    pub fn avformat_free_context(s: *mut c_void);
    pub fn avformat_new_stream(s: *mut c_void, c: *const c_void) -> *mut c_void;
    pub fn avio_open(s: *mut *mut c_void, url: *const c_char, flags: c_int) -> c_int;
    pub fn avio_closep(s: *mut *mut c_void) -> c_int;
    pub fn avformat_write_header(s: *mut c_void, options: *mut *mut c_void) -> c_int;
    pub fn av_interleaved_write_frame(s: *mut c_void, pkt: *mut c_void) -> c_int;
    pub fn av_write_trailer(s: *mut c_void) -> c_int;
}

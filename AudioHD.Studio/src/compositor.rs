use std::ffi::c_void;
use windows::core::PCSTR;
use windows::Win32::Graphics::Direct3D::Fxc::D3DCompile;
use windows::Win32::Graphics::Direct3D::{ID3DBlob, D3D_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP};
use windows::Win32::Graphics::Direct3D11::{
    ID3D11BlendState, ID3D11Buffer, ID3D11Device, ID3D11DeviceContext, ID3D11PixelShader,
    ID3D11Query, ID3D11RenderTargetView, ID3D11SamplerState, ID3D11ShaderResourceView,
    ID3D11Texture2D, ID3D11VertexShader, D3D11_ASYNC_GETDATA_DONOTFLUSH,
    D3D11_BIND_CONSTANT_BUFFER, D3D11_BIND_RENDER_TARGET, D3D11_BIND_SHADER_RESOURCE,
    D3D11_BLEND_DESC, D3D11_BLEND_INV_SRC_ALPHA, D3D11_BLEND_ONE, D3D11_BLEND_OP_ADD,
    D3D11_BUFFER_DESC, D3D11_COLOR_WRITE_ENABLE_ALL, D3D11_COMPARISON_NEVER,
    D3D11_CPU_ACCESS_WRITE, D3D11_FILTER_MIN_MAG_MIP_LINEAR, D3D11_MAPPED_SUBRESOURCE,
    D3D11_MAP_WRITE_DISCARD, D3D11_QUERY_DESC, D3D11_QUERY_DATA_TIMESTAMP_DISJOINT,
    D3D11_QUERY_TIMESTAMP, D3D11_QUERY_TIMESTAMP_DISJOINT, D3D11_RENDER_TARGET_BLEND_DESC,
    D3D11_SAMPLER_DESC, D3D11_SUBRESOURCE_DATA, D3D11_TEXTURE2D_DESC, D3D11_TEXTURE_ADDRESS_CLAMP,
    D3D11_USAGE_DEFAULT, D3D11_USAGE_DYNAMIC, D3D11_VIEWPORT,
};
use windows::Win32::Graphics::Dxgi::Common::{DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_SAMPLE_DESC};

const HLSL_SRC: &str = r#"
cbuffer QuadCB : register(b0) {
    float4 dst_rect; // x, y, w, h in NDC (-1..1)
    float4 uv_rect;  // u0, v0, u1, v1
    float4 tint;     // r, g, b, opacity
};
struct VSOut {
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
};
VSOut VSMain(uint id : SV_VertexID) {
    float2 corner = float2((id & 1) ? 1.0 : 0.0, (id & 2) ? 1.0 : 0.0);
    VSOut o;
    o.pos = float4(dst_rect.x + corner.x * dst_rect.z,
                   dst_rect.y - corner.y * dst_rect.w, 0.0, 1.0);
    o.uv  = float2(lerp(uv_rect.x, uv_rect.z, corner.x),
                   lerp(uv_rect.y, uv_rect.w, corner.y));
    return o;
}
Texture2D tex0 : register(t0);
SamplerState samp0 : register(s0);
float4 PSMain(VSOut i) : SV_TARGET {
    float4 c = tex0.Sample(samp0, i.uv);
    return float4(c.rgb * tint.rgb * tint.a, c.a * tint.a);
}
"#;

#[repr(C)]
struct QuadCB {
    dst_rect: [f32; 4],
    uv_rect: [f32; 4],
    tint: [f32; 4],
}

pub struct GpuTimer {
    slots: Vec<(ID3D11Query, ID3D11Query, ID3D11Query)>,
    write_idx: usize,
    count: usize,
}

impl GpuTimer {
    pub fn new(dev: &ID3D11Device) -> Result<Self, String> {
        let mut slots = Vec::with_capacity(4);
        unsafe {
            for _ in 0..4 {
                let mut dq: Option<ID3D11Query> = None;
                let mut sq: Option<ID3D11Query> = None;
                let mut eq: Option<ID3D11Query> = None;
                dev.CreateQuery(&D3D11_QUERY_DESC { Query: D3D11_QUERY_TIMESTAMP_DISJOINT, MiscFlags: 0 }, Some(&mut dq))
                    .map_err(|e| format!("CreateQuery disjoint: {e}"))?;
                dev.CreateQuery(&D3D11_QUERY_DESC { Query: D3D11_QUERY_TIMESTAMP, MiscFlags: 0 }, Some(&mut sq))
                    .map_err(|e| format!("CreateQuery start: {e}"))?;
                dev.CreateQuery(&D3D11_QUERY_DESC { Query: D3D11_QUERY_TIMESTAMP, MiscFlags: 0 }, Some(&mut eq))
                    .map_err(|e| format!("CreateQuery end: {e}"))?;
                slots.push((dq.unwrap(), sq.unwrap(), eq.unwrap()));
            }
        }
        Ok(Self { slots, write_idx: 0, count: 0 })
    }

    pub fn begin(&self, ctx: &ID3D11DeviceContext) {
        let (ref dq, ref sq, _) = self.slots[self.write_idx];
        unsafe {
            ctx.Begin(dq);
            ctx.End(sq);
        }
    }

    pub fn end_and_try_read(&mut self, ctx: &ID3D11DeviceContext) -> Option<f64> {
        let (ref dq, _, ref eq) = self.slots[self.write_idx];
        unsafe {
            ctx.End(eq);
            ctx.End(dq);
        }
        self.write_idx = (self.write_idx + 1) % self.slots.len();
        self.count += 1;
        if self.count < 3 {
            return None;
        }
        let read_idx = (self.write_idx + 1) % self.slots.len();
        let (ref rdq, ref rsq, ref req) = self.slots[read_idx];
        unsafe {
            let mut disj = D3D11_QUERY_DATA_TIMESTAMP_DISJOINT::default();
            if ctx.GetData(rdq, Some(&mut disj as *mut _ as *mut c_void), std::mem::size_of::<D3D11_QUERY_DATA_TIMESTAMP_DISJOINT>() as u32, D3D11_ASYNC_GETDATA_DONOTFLUSH.0 as u32).is_ok() {
                if !disj.Disjoint.as_bool() && disj.Frequency > 0 {
                    let mut t0: u64 = 0;
                    let mut t1: u64 = 0;
                    if ctx.GetData(rsq, Some(&mut t0 as *mut _ as *mut c_void), 8, D3D11_ASYNC_GETDATA_DONOTFLUSH.0 as u32).is_ok()
                        && ctx.GetData(req, Some(&mut t1 as *mut _ as *mut c_void), 8, D3D11_ASYNC_GETDATA_DONOTFLUSH.0 as u32).is_ok()
                    {
                        return Some((t1.saturating_sub(t0) as f64 / disj.Frequency as f64) * 1000.0);
                    }
                }
            }
        }
        None
    }
}

pub struct GpuCompositor {
    pub width: u32,
    pub height: u32,
    pub canvas_tex: ID3D11Texture2D,
    canvas_rtv: ID3D11RenderTargetView,
    vs: ID3D11VertexShader,
    ps: ID3D11PixelShader,
    cb: ID3D11Buffer,
    sampler: ID3D11SamplerState,
    blend: ID3D11BlendState,
    white_srv: ID3D11ShaderResourceView,
}

impl GpuCompositor {
    pub fn new(dev: &ID3D11Device, width: u32, height: u32) -> Result<Self, String> {
        unsafe {
            let tex_desc = D3D11_TEXTURE2D_DESC {
                Width: width,
                Height: height,
                MipLevels: 1,
                ArraySize: 1,
                Format: DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
                Usage: D3D11_USAGE_DEFAULT,
                BindFlags: (D3D11_BIND_RENDER_TARGET.0 | D3D11_BIND_SHADER_RESOURCE.0) as u32,
                CPUAccessFlags: 0,
                MiscFlags: 0,
            };
            let mut tex_opt: Option<ID3D11Texture2D> = None;
            dev.CreateTexture2D(&tex_desc, None, Some(&mut tex_opt))
                .map_err(|e| format!("CreateTexture2D canvas: {e}"))?;
            let canvas_tex = tex_opt.unwrap();

            let mut rtv_opt: Option<ID3D11RenderTargetView> = None;
            dev.CreateRenderTargetView(&canvas_tex, None, Some(&mut rtv_opt))
                .map_err(|e| format!("CreateRenderTargetView canvas: {e}"))?;
            let canvas_rtv = rtv_opt.unwrap();

            let mut vs_blob: Option<ID3DBlob> = None;
            let mut err_blob: Option<ID3DBlob> = None;
            D3DCompile(
                HLSL_SRC.as_ptr() as *const c_void,
                HLSL_SRC.len(),
                PCSTR::null(),
                None,
                None,
                PCSTR(b"VSMain\0".as_ptr()),
                PCSTR(b"vs_5_0\0".as_ptr()),
                0,
                0,
                &mut vs_blob,
                Some(&mut err_blob),
            )
            .map_err(|e| format!("D3DCompile VS: {e}"))?;
            let vs_b = vs_blob.unwrap();
            let mut vs_opt: Option<ID3D11VertexShader> = None;
            dev.CreateVertexShader(
                std::slice::from_raw_parts(vs_b.GetBufferPointer() as *const u8, vs_b.GetBufferSize()),
                None,
                Some(&mut vs_opt),
            )
            .map_err(|e| format!("CreateVertexShader: {e}"))?;
            let vs = vs_opt.unwrap();

            let mut ps_blob: Option<ID3DBlob> = None;
            D3DCompile(
                HLSL_SRC.as_ptr() as *const c_void,
                HLSL_SRC.len(),
                PCSTR::null(),
                None,
                None,
                PCSTR(b"PSMain\0".as_ptr()),
                PCSTR(b"ps_5_0\0".as_ptr()),
                0,
                0,
                &mut ps_blob,
                Some(&mut err_blob),
            )
            .map_err(|e| format!("D3DCompile PS: {e}"))?;
            let ps_b = ps_blob.unwrap();
            let mut ps_opt: Option<ID3D11PixelShader> = None;
            dev.CreatePixelShader(
                std::slice::from_raw_parts(ps_b.GetBufferPointer() as *const u8, ps_b.GetBufferSize()),
                None,
                Some(&mut ps_opt),
            )
            .map_err(|e| format!("CreatePixelShader: {e}"))?;
            let ps = ps_opt.unwrap();

            let cb_desc = D3D11_BUFFER_DESC {
                ByteWidth: std::mem::size_of::<QuadCB>() as u32,
                Usage: D3D11_USAGE_DYNAMIC,
                BindFlags: D3D11_BIND_CONSTANT_BUFFER.0 as u32,
                CPUAccessFlags: D3D11_CPU_ACCESS_WRITE.0 as u32,
                ..Default::default()
            };
            let mut cb_opt: Option<ID3D11Buffer> = None;
            dev.CreateBuffer(&cb_desc, None, Some(&mut cb_opt))
                .map_err(|e| format!("CreateBuffer CB: {e}"))?;
            let cb = cb_opt.unwrap();

            let samp_desc = D3D11_SAMPLER_DESC {
                Filter: D3D11_FILTER_MIN_MAG_MIP_LINEAR,
                AddressU: D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressV: D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressW: D3D11_TEXTURE_ADDRESS_CLAMP,
                ComparisonFunc: D3D11_COMPARISON_NEVER,
                MaxLOD: f32::MAX,
                ..Default::default()
            };
            let mut samp_opt: Option<ID3D11SamplerState> = None;
            dev.CreateSamplerState(&samp_desc, Some(&mut samp_opt))
                .map_err(|e| format!("CreateSamplerState: {e}"))?;
            let sampler = samp_opt.unwrap();

            let mut blend_desc = D3D11_BLEND_DESC::default();
            blend_desc.RenderTarget[0] = D3D11_RENDER_TARGET_BLEND_DESC {
                BlendEnable: true.into(),
                SrcBlend: D3D11_BLEND_ONE,
                DestBlend: D3D11_BLEND_INV_SRC_ALPHA,
                BlendOp: D3D11_BLEND_OP_ADD,
                SrcBlendAlpha: D3D11_BLEND_ONE,
                DestBlendAlpha: D3D11_BLEND_INV_SRC_ALPHA,
                BlendOpAlpha: D3D11_BLEND_OP_ADD,
                RenderTargetWriteMask: D3D11_COLOR_WRITE_ENABLE_ALL.0 as u8,
            };
            let mut blend_opt: Option<ID3D11BlendState> = None;
            dev.CreateBlendState(&blend_desc, Some(&mut blend_opt))
                .map_err(|e| format!("CreateBlendState: {e}"))?;
            let blend = blend_opt.unwrap();

            let white_px: [u8; 4] = [255, 255, 255, 255];
            let white_desc = D3D11_TEXTURE2D_DESC {
                Width: 1,
                Height: 1,
                MipLevels: 1,
                ArraySize: 1,
                Format: DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
                Usage: D3D11_USAGE_DEFAULT,
                BindFlags: D3D11_BIND_SHADER_RESOURCE.0 as u32,
                ..Default::default()
            };
            let init_data = D3D11_SUBRESOURCE_DATA {
                pSysMem: white_px.as_ptr() as *const c_void,
                SysMemPitch: 4,
                SysMemSlicePitch: 4,
            };
            let mut wtex_opt: Option<ID3D11Texture2D> = None;
            dev.CreateTexture2D(&white_desc, Some(&init_data), Some(&mut wtex_opt))
                .map_err(|e| format!("CreateTexture2D white: {e}"))?;
            let mut wsrv_opt: Option<ID3D11ShaderResourceView> = None;
            dev.CreateShaderResourceView(&wtex_opt.unwrap(), None, Some(&mut wsrv_opt))
                .map_err(|e| format!("CreateShaderResourceView white: {e}"))?;

            Ok(Self {
                width,
                height,
                canvas_tex,
                canvas_rtv,
                vs,
                ps,
                cb,
                sampler,
                blend,
                white_srv: wsrv_opt.unwrap(),
            })
        }
    }

    pub fn begin_frame(&self, ctx: &ID3D11DeviceContext) {
        unsafe {
            let clear = [0.0f32, 0.0, 0.0, 1.0];
            ctx.ClearRenderTargetView(&self.canvas_rtv, &clear);
            ctx.OMSetRenderTargets(Some(&[Some(self.canvas_rtv.clone())]), None);
            let vp = D3D11_VIEWPORT {
                TopLeftX: 0.0,
                TopLeftY: 0.0,
                Width: self.width as f32,
                Height: self.height as f32,
                MinDepth: 0.0,
                MaxDepth: 1.0,
            };
            ctx.RSSetViewports(Some(&[vp]));
            ctx.IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
            ctx.VSSetShader(&self.vs, None);
            ctx.PSSetShader(&self.ps, None);
            ctx.PSSetSamplers(0, Some(&[Some(self.sampler.clone())]));
            ctx.OMSetBlendState(&self.blend, None, 0xffffffff);
        }
    }

    pub fn draw_quad(
        &self,
        ctx: &ID3D11DeviceContext,
        srv: Option<&ID3D11ShaderResourceView>,
        x: f32,
        y: f32,
        w: f32,
        h: f32,
        tint: [f32; 4],
    ) {
        self.draw_quad_cropped(ctx, srv, x, y, w, h, 0.0, 0.0, 0.0, 0.0, 1.0, 1.0, tint);
    }

    pub fn draw_quad_cropped(
        &self,
        ctx: &ID3D11DeviceContext,
        srv: Option<&ID3D11ShaderResourceView>,
        x: f32,
        y: f32,
        w: f32,
        h: f32,
        crop_l: f32,
        crop_r: f32,
        crop_t: f32,
        crop_b: f32,
        tex_w: f32,
        tex_h: f32,
        tint: [f32; 4],
    ) {
        unsafe {
            let ndc_x = (x / self.width as f32) * 2.0 - 1.0;
            let ndc_y = 1.0 - (y / self.height as f32) * 2.0;
            let ndc_w = (w / self.width as f32) * 2.0;
            let ndc_h = (h / self.height as f32) * 2.0;
            let u0 = (crop_l / tex_w.max(1.0)).clamp(0.0, 1.0);
            let v0 = (crop_t / tex_h.max(1.0)).clamp(0.0, 1.0);
            let u1 = (1.0 - crop_r / tex_w.max(1.0)).clamp(0.0, 1.0);
            let v1 = (1.0 - crop_b / tex_h.max(1.0)).clamp(0.0, 1.0);
            let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
            if ctx.Map(&self.cb, 0, D3D11_MAP_WRITE_DISCARD, 0, Some(&mut mapped)).is_ok() {
                let ptr = mapped.pData as *mut QuadCB;
                *ptr = QuadCB {
                    dst_rect: [ndc_x, ndc_y, ndc_w, ndc_h],
                    uv_rect: [u0, v0, u1, v1],
                    tint,
                };
                ctx.Unmap(&self.cb, 0);
            }
            ctx.VSSetConstantBuffers(0, Some(&[Some(self.cb.clone())]));
            ctx.PSSetConstantBuffers(0, Some(&[Some(self.cb.clone())]));
            let s = srv.unwrap_or(&self.white_srv);
            ctx.PSSetShaderResources(0, Some(&[Some(s.clone())]));
            ctx.Draw(4, 0);
        }
    }

    pub fn create_rgba_srv(
        dev: &ID3D11Device,
        w: u32,
        h: u32,
        rgba: &[u8],
    ) -> Result<ID3D11ShaderResourceView, String> {
        // Convertir RGBA -> BGRA y premultiplicar alfa (rgb *= a)
        let mut bgra = vec![0u8; rgba.len()];
        for (src, dst) in rgba.chunks_exact(4).zip(bgra.chunks_exact_mut(4)) {
            let a = src[3] as f32 / 255.0;
            dst[0] = (src[2] as f32 * a).round() as u8; // B
            dst[1] = (src[1] as f32 * a).round() as u8; // G
            dst[2] = (src[0] as f32 * a).round() as u8; // R
            dst[3] = src[3];
        }
        Self::create_bgra_srv(dev, w, h, &bgra)
    }

    pub fn create_text_srv(
        dev: &ID3D11Device,
        w: u32,
        h: u32,
        text: &str,
        font_size: f32,
    ) -> Result<ID3D11ShaderResourceView, String> {
        use windows::core::{Interface, HSTRING};
        use windows::Win32::Graphics::Direct2D::Common::{
            D2D1_ALPHA_MODE_PREMULTIPLIED, D2D1_COLOR_F, D2D1_PIXEL_FORMAT, D2D_RECT_F,
        };
        use windows::Win32::Graphics::Direct2D::{
            D2D1CreateFactory, ID2D1Factory, D2D1_DRAW_TEXT_OPTIONS_NONE,
            D2D1_FACTORY_TYPE_SINGLE_THREADED, D2D1_RENDER_TARGET_PROPERTIES,
            D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE,
        };
        use windows::Win32::Graphics::DirectWrite::{
            DWriteCreateFactory, IDWriteFactory, DWRITE_FACTORY_TYPE_SHARED,
            DWRITE_FONT_STRETCH_NORMAL, DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_WEIGHT_SEMI_BOLD,
        };
        use windows::Win32::Graphics::Dxgi::IDXGISurface;

        unsafe {
            let desc = D3D11_TEXTURE2D_DESC {
                Width: w,
                Height: h,
                MipLevels: 1,
                ArraySize: 1,
                Format: DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
                Usage: D3D11_USAGE_DEFAULT,
                BindFlags: (D3D11_BIND_RENDER_TARGET.0 | D3D11_BIND_SHADER_RESOURCE.0) as u32,
                ..Default::default()
            };
            let mut tex_opt: Option<ID3D11Texture2D> = None;
            dev.CreateTexture2D(&desc, None, Some(&mut tex_opt))
                .map_err(|e| format!("CreateTexture2D text: {e}"))?;
            let tex = tex_opt.unwrap();
            let surf: IDXGISurface = tex.cast().map_err(|e| format!("cast IDXGISurface: {e}"))?;

            let d2d: ID2D1Factory = D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None)
                .map_err(|e| format!("D2D1CreateFactory: {e}"))?;
            let rt_props = D2D1_RENDER_TARGET_PROPERTIES {
                pixelFormat: D2D1_PIXEL_FORMAT {
                    format: DXGI_FORMAT_B8G8R8A8_UNORM,
                    alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
                },
                ..Default::default()
            };
            let rt = d2d
                .CreateDxgiSurfaceRenderTarget(&surf, &rt_props)
                .map_err(|e| format!("CreateDxgiSurfaceRenderTarget: {e}"))?;
            rt.SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);

            let dwrite: IDWriteFactory = DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED)
                .map_err(|e| format!("DWriteCreateFactory: {e}"))?;
            let font_name = HSTRING::from("Segoe UI Variable");
            let locale = HSTRING::from("es-MX");
            let fmt = dwrite
                .CreateTextFormat(
                    &font_name,
                    None,
                    DWRITE_FONT_WEIGHT_SEMI_BOLD,
                    DWRITE_FONT_STYLE_NORMAL,
                    DWRITE_FONT_STRETCH_NORMAL,
                    font_size,
                    &locale,
                )
                .map_err(|e| format!("CreateTextFormat: {e}"))?;

            let bg = D2D1_COLOR_F { r: 0.07, g: 0.075, b: 0.09, a: 0.82 };
            let fg = D2D1_COLOR_F { r: 0.93, g: 0.94, b: 0.95, a: 1.0 };
            let brush = rt.CreateSolidColorBrush(&fg, None).map_err(|e| format!("brush: {e}"))?;
            let wtext: Vec<u16> = text.encode_utf16().collect();
            let rect = D2D_RECT_F { left: 12.0, top: 8.0, right: w as f32 - 8.0, bottom: h as f32 };

            rt.BeginDraw();
            rt.Clear(Some(&bg));
            rt.DrawText(&wtext, &fmt, &rect, &brush, D2D1_DRAW_TEXT_OPTIONS_NONE, Default::default());
            rt.EndDraw(None, None).map_err(|e| format!("EndDraw: {e}"))?;

            let mut srv_opt: Option<ID3D11ShaderResourceView> = None;
            dev.CreateShaderResourceView(&tex, None, Some(&mut srv_opt))
                .map_err(|e| format!("CreateShaderResourceView text: {e}"))?;
            Ok(srv_opt.unwrap())
        }
    }

    pub fn create_bgra_srv(
        dev: &ID3D11Device,
        w: u32,
        h: u32,
        rgba: &[u8],
    ) -> Result<ID3D11ShaderResourceView, String> {
        unsafe {
            let desc = D3D11_TEXTURE2D_DESC {
                Width: w,
                Height: h,
                MipLevels: 1,
                ArraySize: 1,
                Format: DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
                Usage: D3D11_USAGE_DEFAULT,
                BindFlags: D3D11_BIND_SHADER_RESOURCE.0 as u32,
                ..Default::default()
            };
            let init = D3D11_SUBRESOURCE_DATA {
                pSysMem: rgba.as_ptr() as *const c_void,
                SysMemPitch: w * 4,
                SysMemSlicePitch: w * h * 4,
            };
            let mut tex_opt: Option<ID3D11Texture2D> = None;
            dev.CreateTexture2D(&desc, Some(&init), Some(&mut tex_opt))
                .map_err(|e| format!("CreateTexture2D srv: {e}"))?;
            let mut srv_opt: Option<ID3D11ShaderResourceView> = None;
            dev.CreateShaderResourceView(&tex_opt.unwrap(), None, Some(&mut srv_opt))
                .map_err(|e| format!("CreateShaderResourceView: {e}"))?;
            Ok(srv_opt.unwrap())
        }
    }
}

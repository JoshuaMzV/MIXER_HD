use std::ffi::c_void;
use windows::core::PCSTR;
use windows::Win32::Graphics::Direct3D::Fxc::D3DCompile;
use windows::Win32::Graphics::Direct3D::{ID3DBlob, D3D_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP};
use windows::Win32::Graphics::Direct3D11::{
    ID3D11BlendState, ID3D11Buffer, ID3D11Device, ID3D11DeviceContext, ID3D11PixelShader,
    ID3D11RenderTargetView, ID3D11SamplerState, ID3D11ShaderResourceView, ID3D11Texture2D,
    ID3D11VertexShader, D3D11_BIND_CONSTANT_BUFFER, D3D11_BIND_RENDER_TARGET,
    D3D11_BIND_SHADER_RESOURCE, D3D11_BLEND_DESC, D3D11_BLEND_INV_SRC_ALPHA, D3D11_BLEND_ONE,
    D3D11_BLEND_OP_ADD, D3D11_BUFFER_DESC, D3D11_COLOR_WRITE_ENABLE_ALL,
    D3D11_COMPARISON_NEVER, D3D11_CPU_ACCESS_WRITE, D3D11_FILTER_MIN_MAG_MIP_LINEAR,
    D3D11_MAPPED_SUBRESOURCE, D3D11_MAP_WRITE_DISCARD, D3D11_RENDER_TARGET_BLEND_DESC,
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
    float4 c = tex0.Sample(samp0, i.uv) * tint;
    return float4(c.rgb * c.a, c.a);
}
"#;

#[repr(C)]
struct QuadCB {
    dst_rect: [f32; 4],
    uv_rect: [f32; 4],
    tint: [f32; 4],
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
        unsafe {
            let ndc_x = (x / self.width as f32) * 2.0 - 1.0;
            let ndc_y = 1.0 - (y / self.height as f32) * 2.0;
            let ndc_w = (w / self.width as f32) * 2.0;
            let ndc_h = (h / self.height as f32) * 2.0;
            let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
            if ctx.Map(&self.cb, 0, D3D11_MAP_WRITE_DISCARD, 0, Some(&mut mapped)).is_ok() {
                let ptr = mapped.pData as *mut QuadCB;
                *ptr = QuadCB {
                    dst_rect: [ndc_x, ndc_y, ndc_w, ndc_h],
                    uv_rect: [0.0, 0.0, 1.0, 1.0],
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

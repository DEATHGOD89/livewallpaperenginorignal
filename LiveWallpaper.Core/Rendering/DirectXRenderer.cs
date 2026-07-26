using System;
using System.Threading;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace LiveWallpaper.Core.Rendering
{
    public class DirectXRenderer : IDisposable
    {
        public ID3D11Device Device { get; }
        public ID3D11DeviceContext Context { get; }
        public IDXGISwapChain1 SwapChain { get; private set; }

        private ID3D11VertexShader _vertexShader;
        private ID3D11PixelShader _pixelShader;
        private ID3D11SamplerState _sampler;

        private ID3D11Texture2D? _shaderTexture;
        private ID3D11ShaderResourceView? _srvY;
        private ID3D11ShaderResourceView? _srvUV;
        private ID3D11RenderTargetView? _rtv;
        private ID3D11Buffer _constantBuffer;
        private int _texWidth = 0;
        private int _texHeight = 0;

        public DirectXRenderer(int width, int height, IntPtr? targetHwnd = null)
        {
            var deviceFlags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;

            ID3D11Device device = null;
            ID3D11DeviceContext context = null;
            Exception lastEx = null;
            for (int i = 0; i < 10; i++)
            {
                try
                {
                    D3D11.D3D11CreateDevice(
                        null, DriverType.Hardware, deviceFlags, null,
                        out device, out context).CheckError();
                    break;
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                    device?.Dispose();
                    context?.Dispose();
                    device = null;
                    context = null;
                    Thread.Sleep(500);
                }
            }
            if (device == null)
                throw new InvalidOperationException("D3D11 device creation failed after 10 retries", lastEx);
            
            Device = device;
            Context = context;

            using var dxgiDevice = Device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDevice.GetAdapter();
            using var factory = adapter.GetParent<IDXGIFactory2>();

            var swapChainDesc = new SwapChainDescription1
            {
                Width = (uint)width,
                Height = (uint)height,
                Format = Format.B8G8R8A8_UNorm,
                BufferCount = 2,
                BufferUsage = Usage.RenderTargetOutput,
                SampleDescription = new SampleDescription(1, 0),
                SwapEffect = SwapEffect.FlipSequential,
                AlphaMode = AlphaMode.Premultiplied
            };

            if (targetHwnd.HasValue)
            {
                swapChainDesc.AlphaMode = AlphaMode.Ignore;
                SwapChain = factory.CreateSwapChainForHwnd(dxgiDevice, targetHwnd.Value, swapChainDesc);
                factory.MakeWindowAssociation(targetHwnd.Value, WindowAssociationFlags.IgnoreAll);
            }
            else
            {
                swapChainDesc.AlphaMode = AlphaMode.Premultiplied;
                SwapChain = factory.CreateSwapChainForComposition(dxgiDevice, swapChainDesc);
            }

            InitShaders();
        }

        private void InitShaders()
        {
            var vsSource = @"
cbuffer Constants : register(b0) {
    float4 uvTransform; // x=scaleX, y=scaleY, z=offsetX, w=offsetY
};

struct VS_IN {
    uint vI : SV_VertexID;
};
struct PS_IN {
    float4 pos : SV_POSITION;
    float2 uv : TEXCOORD;
};

PS_IN VSMain(VS_IN input) {
    PS_IN output;
    float2 raw_uv = float2((input.vI << 1) & 2, input.vI & 2);
    
    // Apply UniformToFill transform
    output.uv = raw_uv * uvTransform.xy + uvTransform.zw;
    
    output.pos = float4(raw_uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return output;
}";

            var psSource = @"
Texture2D<float> texY : register(t0);
Texture2D<float2> texUV : register(t1);
SamplerState sampl : register(s0);

struct PS_IN {
    float4 pos : SV_POSITION;
    float2 uv : TEXCOORD;
};

float4 PSMain(PS_IN input) : SV_Target {
    float y = texY.Sample(sampl, input.uv);
    float2 uv = texUV.Sample(sampl, input.uv);
    
    // BT.709 Limited Range (16-235) to Full Range RGB
    y = 1.164383 * (y - 0.062745);
    uv = uv - 0.5;
    
    float r = y + 1.5748 * uv.y;
    float g = y - 0.1873 * uv.x - 0.4681 * uv.y;
    float b = y + 1.8556 * uv.x;
    
    return float4(saturate(r), saturate(g), saturate(b), 1.0);
}";

            Vortice.D3DCompiler.Compiler.Compile(vsSource, "VSMain", "vsMain", "vs_5_0", out Vortice.Direct3D.Blob vsBlob, out Vortice.Direct3D.Blob vsError);
            // A failed compile used to null-ref on vsBlob with the real error hidden
            // in an invisible Console (WinExe) — surface it in the exception instead.
            if (vsBlob == null)
            {
                string err = vsError != null ? vsError.AsString() : "unknown error";
                vsError?.Dispose();
                throw new InvalidOperationException("Vertex shader compile failed: " + err);
            }
            if (vsError != null) { Console.WriteLine("VS Warning: " + vsError.AsString()); vsError.Dispose(); }
            _vertexShader = Device.CreateVertexShader(vsBlob.AsBytes());
            vsBlob.Dispose();

            Vortice.D3DCompiler.Compiler.Compile(psSource, "PSMain", "psMain", "ps_5_0", out Vortice.Direct3D.Blob psBlob, out Vortice.Direct3D.Blob psError);
            if (psBlob == null)
            {
                string err = psError != null ? psError.AsString() : "unknown error";
                psError?.Dispose();
                throw new InvalidOperationException("Pixel shader compile failed: " + err);
            }
            if (psError != null) { Console.WriteLine("PS Warning: " + psError.AsString()); psError.Dispose(); }
            _pixelShader = Device.CreatePixelShader(psBlob.AsBytes());
            psBlob.Dispose();

            _sampler = Device.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp
            });

            _constantBuffer = Device.CreateBuffer(new BufferDescription
            {
                ByteWidth = 16,
                Usage = ResourceUsage.Dynamic,
                BindFlags = BindFlags.ConstantBuffer,
                CPUAccessFlags = CpuAccessFlags.Write,
                MiscFlags = ResourceOptionFlags.None
            });
        }

        public ID3D11Texture2D GetBackBuffer()
        {
            return SwapChain.GetBuffer<ID3D11Texture2D>(0);
        }

        public void DrawNV12Data(IntPtr nv12Data, int width, int height, int actualWidth, int actualHeight)
        {
            EnsureShaderTexture(width, height);

            uint rowPitch = (uint)width;
            uint depthPitch = (uint)(height * width);
            IntPtr uvData = nv12Data + width * height;

            unsafe
            {
                Context.UpdateSubresource((ID3D11Resource)_shaderTexture, 0u, null, nv12Data, rowPitch, depthPitch);
                Context.UpdateSubresource((ID3D11Resource)_shaderTexture, 1u, null, uvData, rowPitch, depthPitch / 2);
            }

            RenderFrame(actualWidth, actualHeight);
        }

        private void EnsureShaderTexture(int width, int height)
        {
            if (_shaderTexture != null && _texWidth == width && _texHeight == height)
                return;

            _srvY?.Dispose();
            _srvUV?.Dispose();
            _shaderTexture?.Dispose();

            _texWidth = width;
            _texHeight = height;

            var newDesc = new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                Format = Format.NV12,
                MipLevels = 1,
                ArraySize = 1,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource,
                MiscFlags = ResourceOptionFlags.None
            };

            try
            {
                _shaderTexture = Device.CreateTexture2D(newDesc);
            }
            catch
            {
                newDesc.BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget;
                _shaderTexture = Device.CreateTexture2D(newDesc);
            }

            var srvDescY = new ShaderResourceViewDescription
            {
                Format = Format.R8_UNorm,
                ViewDimension = ShaderResourceViewDimension.Texture2D,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1, MostDetailedMip = 0 }
            };
            _srvY = Device.CreateShaderResourceView(_shaderTexture, srvDescY);

            var srvDescUV = new ShaderResourceViewDescription
            {
                Format = Format.R8G8_UNorm,
                ViewDimension = ShaderResourceViewDimension.Texture2D,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1, MostDetailedMip = 0 }
            };
            _srvUV = Device.CreateShaderResourceView(_shaderTexture, srvDescUV);
        }

        private void RenderFrame(int actualWidth, int actualHeight)
        {
            // Cache the render-target view instead of recreating it every frame.
            // (Valid for D3D11 flip-model swapchains: the runtime rotates buffer 0
            // internally, so the buffer-0 RTV always targets the current back buffer.)
            if (_rtv == null)
            {
                using var backBuffer = GetBackBuffer();
                _rtv = Device.CreateRenderTargetView(backBuffer);
            }

            Context.OMSetRenderTargets(_rtv);
            Context.RSSetViewport(new Viewport(0, 0, SwapChain.Description1.Width, SwapChain.Description1.Height));

            float videoRatio = (float)actualWidth / actualHeight;
            float screenRatio = (float)SwapChain.Description1.Width / SwapChain.Description1.Height;

            float uvScaleX = (float)actualWidth / _texWidth;
            float uvScaleY = (float)actualHeight / _texHeight;

            float scaleX = uvScaleX;
            float scaleY = uvScaleY;
            float offsetX = 0.0f;
            float offsetY = 0.0f;

            if (videoRatio > screenRatio)
            {
                scaleX = screenRatio / videoRatio * uvScaleX;
                offsetX = (uvScaleX - scaleX) / 2.0f;
            }
            else
            {
                scaleY = videoRatio / screenRatio * uvScaleY;
                offsetY = (uvScaleY - scaleY) / 2.0f;
            }

            Context.Map(_constantBuffer, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None, out var mappedResource);
            unsafe
            {
                float* data = (float*)mappedResource.DataPointer;
                data[0] = scaleX;
                data[1] = scaleY;
                data[2] = offsetX;
                data[3] = offsetY;
            }
            Context.Unmap(_constantBuffer, 0);

            Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            Context.VSSetShader(_vertexShader);
            Context.VSSetConstantBuffer(0, _constantBuffer);
            Context.PSSetShader(_pixelShader);

            Context.PSSetShaderResources(0, 2, new ID3D11ShaderResourceView[] { _srvY!, _srvUV! });
            Context.PSSetSampler(0, _sampler);

            Context.Draw(3, 0);

            Context.PSSetShaderResources(0, 2, new ID3D11ShaderResourceView[] { null!, null! });
        }

        public Result Present(int syncInterval)
        {
            return SwapChain.Present((uint)syncInterval, PresentFlags.None);
        }

        public Result CheckDeviceStatus()
        {
            try
            {
                var reason = Device.DeviceRemovedReason;
                return reason;
            }
            catch
            {
                return new Result(DXGI_ERROR_DEVICE_REMOVED);
            }
        }

        private const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);

        public bool RecreateSwapChain(IntPtr newHwnd, int width, int height)
        {
            try
            {
                _srvY?.Dispose();
                _srvUV?.Dispose();
                _shaderTexture?.Dispose();
                _shaderTexture = null;
                _srvY = null;
                _srvUV = null;
                _texWidth = 0;
                _texHeight = 0;

                _rtv?.Dispose();
                _rtv = null;

                SwapChain?.Dispose();

                using var dxgiDevice = Device.QueryInterface<IDXGIDevice>();
                using var adapter = dxgiDevice.GetAdapter();
                using var factory = adapter.GetParent<IDXGIFactory2>();

                var swapChainDesc = new SwapChainDescription1
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    Format = Format.B8G8R8A8_UNorm,
                    BufferCount = 2,
                    BufferUsage = Usage.RenderTargetOutput,
                    SampleDescription = new SampleDescription(1, 0),
                SwapEffect = SwapEffect.FlipSequential,
                    AlphaMode = AlphaMode.Ignore
                };

                SwapChain = factory.CreateSwapChainForHwnd(dxgiDevice, newHwnd, swapChainDesc);
                factory.MakeWindowAssociation(newHwnd, WindowAssociationFlags.IgnoreAll);

                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Renderer] RecreateSwapChain failed: {ex.Message}");
                return false;
            }
        }

        public void Dispose()
        {
            _srvY?.Dispose();
            _srvUV?.Dispose();
            _rtv?.Dispose();
            _shaderTexture?.Dispose();
            _vertexShader?.Dispose();
            _pixelShader?.Dispose();
            _constantBuffer?.Dispose();
            _sampler?.Dispose();
            SwapChain?.Dispose();
            Context?.Dispose();
            Device?.Dispose();
        }
    }
}

using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;

namespace VSDirector.Rendering;

/// <summary>Pack top-down NV12 into a BGRA readback, four bytes per texel.
/// This keeps the existing asynchronous PBO path for both planes.</summary>
internal sealed class DirectorLiveNv12Converter : IDisposable
{
    private readonly FrameBufferRef target;
    private int program, texture, vao;

    private const string Vertex = """
        #version 330 core
        void main() {
            vec2 p = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2);
            gl_Position = vec4(p * 2.0 - 1.0, 0, 1);
        }
        """;

    private const string Fragment = """
        #version 330 core
        uniform sampler2D source;
        out vec4 packedBytes;

        // Limited-range BT.709. Sample chroma at the centre of each 2x2 block.
        float luma(ivec2 p) {
            return (16.0 + 219.0 * dot(texelFetch(source, p, 0).rgb, vec3(.2126, .7152, .0722))) / 255.0;
        }
        vec2 chroma(ivec2 p) {
            vec3 rgb = .25 * (texelFetch(source, p, 0).rgb
                + texelFetch(source, p + ivec2(1,0), 0).rgb
                + texelFetch(source, p + ivec2(0,1), 0).rgb
                + texelFetch(source, p + ivec2(1,1), 0).rgb);
            return (128.0 + 224.0 * vec2(dot(rgb, vec3(-.114572, -.385428, .5)),
                                         dot(rgb, vec3(.5, -.454153, -.045847)))) / 255.0;
        }
        void main() {
            int h = textureSize(source, 0).y;
            int x = int(gl_FragCoord.x) * 4;
            int y = int(gl_FragCoord.y);
            if (y < h) {
                int row = h - 1 - y;
                packedBytes = vec4(luma(ivec2(x, row)), luma(ivec2(x+1, row)),
                                   luma(ivec2(x+2, row)), luma(ivec2(x+3, row))).bgra;
            } else {
                int row = h - 2 - 2 * (y - h);
                packedBytes = vec4(chroma(ivec2(x, row)), chroma(ivec2(x+2, row))).bgra;
            }
        }
        """;

    internal DirectorLiveNv12Converter(int width, int height)
    {
        target = new FrameBufferRef { Width = width / 4, Height = height + height / 2 };
        if (width % 4 != 0 || height % 2 != 0 || target.Height > GL.GetInteger(GetPName.MaxTextureSize))
            throw new NotSupportedException("The selected video dimensions cannot be packed into an NV12 texture.");

        using var state = new DirectorCreationRenderState();
        using var buffers = new DirectorCreationSelectionState();
        int unpack = GL.GetInteger(GetPName.PixelUnpackBufferBinding);
        try
        {
            program = GL.CreateProgram();
            Attach(ShaderType.VertexShader, Vertex);
            Attach(ShaderType.FragmentShader, Fragment);
            GL.LinkProgram(program);
            GL.GetProgram(program, GetProgramParameterName.LinkStatus, out int linked);
            if (linked == 0) throw new InvalidOperationException(GL.GetProgramInfoLog(program));
            vao = GL.GenVertexArray();
            texture = GL.GenTexture();
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.BindTexture(TextureTarget.Texture2D, texture);
            GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);
            GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, target.Width, target.Height,
                0, PixelFormat.Rgba, PixelType.UnsignedByte, IntPtr.Zero);
            target.FboId = GL.GenFramebuffer();
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, target.FboId);
            GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
                TextureTarget.Texture2D, texture, 0);
            if (GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer) != FramebufferErrorCode.FramebufferComplete)
                throw new InvalidOperationException("Incomplete NV12 framebuffer.");
        }
        catch
        {
            Dispose();
            throw;
        }
        finally { GL.BindBuffer(BufferTarget.PixelUnpackBuffer, unpack); }
    }

    private void Attach(ShaderType type, string code)
    {
        int shader = GL.CreateShader(type);
        try
        {
            GL.ShaderSource(shader, code);
            GL.CompileShader(shader);
            GL.GetShader(shader, ShaderParameter.CompileStatus, out int compiled);
            if (compiled == 0) throw new InvalidOperationException(GL.GetShaderInfoLog(shader));
            GL.AttachShader(program, shader);
        }
        finally { GL.DeleteShader(shader); }
    }

    internal IntPtr Submit(DirectorOpenGlPboApi gl, int buffer, int sourceTexture)
    {
        using var state = new DirectorCreationRenderState();
        using var buffers = new DirectorCreationSelectionState();
        GL.ActiveTexture(TextureUnit.Texture0);
        int sampler = GL.GetInteger(GetPName.SamplerBinding);
        int pack = GL.GetInteger(GetPName.PixelPackBufferBinding);
        int alignment = GL.GetInteger(GetPName.PackAlignment);
        int rowLength = GL.GetInteger(GetPName.PackRowLength);
        int skipRows = GL.GetInteger(GetPName.PackSkipRows);
        int skipPixels = GL.GetInteger(GetPName.PackSkipPixels);
        bool dither = GL.IsEnabled(EnableCap.Dither);
        try
        {
            buffers.Begin(target, union: false);
            GL.Disable(EnableCap.Dither);
            GL.BindSampler(0, 0);
            GL.BindTexture(TextureTarget.Texture2D, sourceTexture);
            GL.UseProgram(program);
            GL.BindVertexArray(vao);
            GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
            GL.PixelStore(PixelStoreParameter.PackAlignment, 4);
            GL.PixelStore(PixelStoreParameter.PackRowLength, 0);
            GL.PixelStore(PixelStoreParameter.PackSkipRows, 0);
            GL.PixelStore(PixelStoreParameter.PackSkipPixels, 0);
            return gl.SubmitRead(buffer, target.Width, target.Height);
        }
        finally
        {
            GL.PixelStore(PixelStoreParameter.PackAlignment, alignment);
            GL.PixelStore(PixelStoreParameter.PackRowLength, rowLength);
            GL.PixelStore(PixelStoreParameter.PackSkipRows, skipRows);
            GL.PixelStore(PixelStoreParameter.PackSkipPixels, skipPixels);
            GL.BindBuffer(BufferTarget.PixelPackBuffer, pack);
            GL.BindSampler(0, sampler);
            if (dither) GL.Enable(EnableCap.Dither);
        }
    }

    public void Dispose()
    {
        if (target.FboId > 0) GL.DeleteFramebuffer(target.FboId);
        if (texture != 0) GL.DeleteTexture(texture);
        if (vao != 0) GL.DeleteVertexArray(vao);
        if (program != 0) GL.DeleteProgram(program);
        target.FboId = texture = vao = program = 0;
    }
}

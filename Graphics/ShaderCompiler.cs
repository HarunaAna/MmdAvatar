using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace MmdAvatar.Graphics;

/// <summary>
/// Compiles embedded HLSL shaders using Windows' built-in d3dcompiler_47.dll.
/// No external SDK or fxc.exe required on end-user machines.
/// </summary>
public static unsafe class ShaderCompiler
{
    private const uint D3dCompileOptimizationLevel3 = 1u << 15;
    private const uint D3dCompileEnableStrictness = 1u << 11;

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern int D3DCompile(
        byte* pSrcData,
        nuint srcDataSize,
        sbyte* pSourceName,
        void* pDefines,
        void* pInclude,
        sbyte* pEntrypoint,
        sbyte* pTarget,
        uint flags1,
        uint flags2,
        ID3DBlob** ppCode,
        ID3DBlob** ppErrorMsgs);

    public static byte[] LoadEmbeddedHlsl(string resourceName = "MmdAvatar.Shaders.MmdShader.hlsl")
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(resourceName)
            ?? throw new FileNotFoundException($"Missing embedded shader resource: {resourceName}");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    public static byte[] Compile(byte[] hlslSource, string entryPoint, string target, string sourceName = "MmdShader.hlsl")
    {
        var nameBytes = Encoding.ASCII.GetBytes(sourceName + "\0");
        var entryBytes = Encoding.ASCII.GetBytes(entryPoint + "\0");
        var targetBytes = Encoding.ASCII.GetBytes(target + "\0");

        ID3DBlob* code = null;
        ID3DBlob* errors = null;

        try
        {
            fixed (byte* pSrc = hlslSource, pName = nameBytes, pEntry = entryBytes, pTarget = targetBytes)
            {
                int hr = D3DCompile(
                    pSrc,
                    (nuint)hlslSource.Length,
                    (sbyte*)pName,
                    null,
                    null,
                    (sbyte*)pEntry,
                    (sbyte*)pTarget,
                    D3dCompileEnableStrictness | D3dCompileOptimizationLevel3,
                    0,
                    &code,
                    &errors);

                if (hr < 0 || code == null)
                {
                    string errText = "";
                    if (errors != null)
                    {
                        var ptr = (byte*)errors->GetBufferPointer();
                        var len = (int)errors->GetBufferSize();
                        if (ptr != null && len > 0)
                            errText = Encoding.UTF8.GetString(ptr, len).TrimEnd('\0');
                    }
                    throw new InvalidOperationException($"HLSL compile failed ({entryPoint}/{target}, hr=0x{hr:X8}): {errText}");
                }

                int size = (int)code->GetBufferSize();
                var result = new byte[size];
                Marshal.Copy((nint)code->GetBufferPointer(), result, 0, size);
                return result;
            }
        }
        finally
        {
            if (code != null) code->Release();
            if (errors != null) errors->Release();
        }
    }
}

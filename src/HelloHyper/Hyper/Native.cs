using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HelloHyper.Hyper;

// All interop structs are `ref struct`: they point into native memory that is only
// valid during a single FFI call, so the compiler must stop them from being stored
// in fields of classes, boxed, captured by lambdas, or held across `await`.

[StructLayout(LayoutKind.Sequential)]
internal unsafe ref struct HsStr
{
    public byte* Ptr;
    public nuint Len;

    public HsStr(byte* ptr, int len) { Ptr = ptr; Len = (nuint)len; }

    public readonly ReadOnlySpan<byte> Span => Ptr == null ? default : new ReadOnlySpan<byte>(Ptr, checked((int)Len));
}

[StructLayout(LayoutKind.Sequential)]
internal ref struct HsHeader
{
    public HsStr Name;
    public HsStr Value;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe ref struct HsRequest
{
    public HsStr Method;
    public HsStr Path;
    public HsStr Query;
    public HsStr Protocol;
    public HsHeader* Headers;
    public nuint HeadersLen;
    public HsStr Body;
    public ulong ConnectionId;
    public HsSocketAddr RemoteAddr;
    public HsSocketAddr LocalAddr;
    public HsStr Scheme;
}

/// <summary>Optional settings for <c>hs_start_ex</c>; empty strings mean "not set".</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe ref struct HsOptions
{
    public HsStr TlsCertPem;
    public HsStr TlsKeyPem;
}

/// <summary>Binary socket address (plain data, safe to copy and keep).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct HsSocketAddr
{
    public byte Family; // 4, 6 or 0 (unknown)
    public ushort Port;
    public uint ScopeId;
    public Addr16 Addr;

    [InlineArray(16)]
    public struct Addr16 { private byte _e; }

    public readonly IPAddress? ToIPAddress() => Family switch
    {
        4 => new IPAddress(((ReadOnlySpan<byte>)Addr)[..4]),
        6 => new IPAddress(Addr, ScopeId),
        _ => null,
    };
}

/// <summary>
/// Target of the native callback. An abstract class rather than an interface: the per-request
/// call from FFI is a plain virtual call (no interface dispatch, notably cheaper under Native AOT).
/// </summary>
internal abstract class RequestDispatcher
{
    /// <summary>Called on a hyper (tokio) thread. Must copy everything it needs and return quickly.</summary>
    public abstract void Dispatch(ref readonly HsRequest request, nint responder);
}

internal static unsafe partial class Native
{
    private const string Lib = "hyper_server";

    [LibraryImport(Lib)]
    public static partial int hs_start(
        byte* addr, nuint addrLen,
        delegate* unmanaged[Cdecl]<nint, HsRequest*, nint, void> callback,
        nint userData,
        nint* outServer);

    [LibraryImport(Lib)]
    public static partial int hs_start_ex(
        byte* addr, nuint addrLen,
        HsOptions* options,
        delegate* unmanaged[Cdecl]<nint, HsRequest*, nint, void> callback,
        nint userData,
        nint* outServer);

    [LibraryImport(Lib)]
    public static partial ushort hs_local_port(nint server);

    [LibraryImport(Lib)]
    public static partial int hs_respond(
        nint responder, ushort status,
        HsHeader* headers, nuint headersLen,
        byte* body, nuint bodyLen);

    [LibraryImport(Lib)]
    public static partial void hs_stop(nint server, uint gracefulTimeoutMs);

    [LibraryImport(Lib)]
    public static partial nuint hs_request_size();

    [LibraryImport(Lib)]
    public static partial nuint hs_socket_addr_size();

    /// <summary>Fails fast if the C# struct layouts drifted from the Rust ones.</summary>
    public static void VerifyAbi()
    {
        if (hs_request_size() != (nuint)sizeof(HsRequest) || hs_socket_addr_size() != (nuint)sizeof(HsSocketAddr))
            throw new InvalidOperationException(
                $"hyper_server ABI mismatch: HsRequest {hs_request_size()} vs {sizeof(HsRequest)}, " +
                $"HsSocketAddr {hs_socket_addr_size()} vs {sizeof(HsSocketAddr)}.");
    }

    public static delegate* unmanaged[Cdecl]<nint, HsRequest*, nint, void> OnRequestPtr => &OnRequest;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnRequest(nint userData, HsRequest* request, nint responder)
    {
        // Exceptions must never escape into native code.
        try
        {
            // The handle always targets a RequestDispatcher (see HyperServer.StartAsync).
            var dispatcher = Unsafe.As<RequestDispatcher>(GCHandle.FromIntPtr(userData).Target!);
            dispatcher.Dispatch(ref *request, responder);
        }
        catch
        {
            hs_respond(responder, 500, null, 0, null, 0);
        }
    }
}

// The one fixture for rows whose refused connect must rest on a port the row itself holds,
// shared by the test assemblies that have such rows — issues #461 (born) and #527 (lifted here).
//
// WHY IT LIVES HERE RATHER THAN IN A TEST ASSEMBLY
// ───────────────────────────────────────────────
// It was born `private sealed` inside
// Vouchfx.Steps.CacheAssert.Elasticsearch.Tests/CacheAssertElasticsearchEmitTests.cs, where #461
// replaced a hard-coded port with a held reservation. Four other files in three other assemblies
// still named a port. Seven of those namings were the #461 defect proper — the row's expectation
// was that a connect is refused, which rested on a belief about the host rather than on anything
// the test established. The remaining two were staged connection values that no code ever dials
// (template resolution throws first), converted for uniformity while the files were open, so that
// neither file mixes the two kinds of port literal. A private nested class cannot be seen from
// another assembly, so the choice was four more copies or a lift. #527 lifted it.
//
// Copies of this particular fixture drift in the direction that silently disarms it: the value is
// entirely in the socket staying OPEN for the row's lifetime, and a copy that closes it after
// reading the port back still compiles, still passes, and is back to asserting a belief. One
// definition is the only way that property stays reviewed in one place.
//
// The standing BCL-only constraint of this project is met: System.Net.Sockets is BCL, so this
// adds no ProjectReference and no package, and any test assembly can reference it.
using System.Net;
using System.Net.Sockets;

namespace Vouchfx.TestSupport;

/// <summary>
/// A loopback endpoint that cannot answer, for rows that need a connect to be refused.  A TCP
/// socket is bound to an OS-allocated port and <see cref="Socket.Listen(int)"/> is never called;
/// the socket is held until <see cref="Dispose"/>.
/// </summary>
/// <remarks>
/// <para>
/// Why nothing answers: binding without listening puts no listening endpoint on the port, so an
/// inbound SYN is answered with RST and the connect fails with
/// <see cref="SocketError.ConnectionRefused"/>, which each consuming provider maps to
/// <c>EnvironmentError</c> — the verdict those rows assert.  MEASURED on this host (Windows
/// 10.0.26200, 2026-09-18): a connect to a held, non-listening reservation returns
/// <c>ConnectionRefused</c>, and no netstat row exists for the port at all.  MEASURED separately
/// on Linux (Ubuntu 24.04.4 LTS, x86-64, 2026-09-22): the same connect returns
/// <c>ConnectionRefused</c> too, unaffected by the <c>SO_REUSEADDR</c> handling below — that
/// touches only the reuse flag and never calls <see cref="Socket.Listen(int)"/>, so this half of
/// the contract held on Linux throughout; only the HOLD half (next paragraph) needed work.
/// </para>
/// <para>
/// Why it stays dead — the point of holding the socket rather than releasing it: while the
/// reservation is open the OS will not give the port to anything else, so there is no window in
/// which a stranger can answer.  MEASURED on this host (same run): a second bind of a held port
/// fails with <c>AddressAlreadyInUse</c>, a second bind that first sets <c>SO_REUSEADDR</c> fails
/// with <c>AccessDenied</c>, and after <see cref="Dispose"/> the port binds again — so the
/// reservation releases cleanly.  The alternative shape — bind to port 0, read the port back,
/// close the socket, then use the number — is what a test needs when it must LISTEN on the port
/// itself, and it is exactly what must not be used here: from the moment it closes, the port is
/// dead only by assumption, and the port it returns is in the ephemeral range the allocator draws
/// from.  That assumption is the defect #461 was filed for.
/// </para>
/// <para>
/// The HOLD half above was, until now, Windows-measured only, and it does not carry over to
/// Linux unaided: MEASURED on Linux (Ubuntu 24.04.4 LTS, x86-64, 2026-09-22), a bare reservation
/// is NOT exclusive there on its own — an ordinary second bind of the same address:port
/// SUCCEEDS. The cause is <c>SystemNative_Bind</c> (dotnet/runtime,
/// <c>src/native/libs/System.Native/pal_networking.c</c>), which sets <c>SO_REUSEADDR</c> on the
/// socket immediately before every TCP <see cref="Socket.Bind(EndPoint)"/> call on Unix —
/// unconditionally, and on both sides of a race, so the reservation and any "intruder" both
/// carry it by construction. Linux permits two <c>SO_REUSEADDR</c> sockets to share an
/// address:port as long as neither is listening, which is exactly this type's shape: a plain
/// bind of an already-bound port is EADDRINUSE on Linux only when NEITHER socket carries
/// <c>SO_REUSEADDR</c>, and .NET's own <see cref="Socket.Bind(EndPoint)"/> forces it onto every
/// socket created as <see cref="ProtocolType.Tcp"/>, so that premise does not hold for .NET
/// specifically.
/// </para>
/// <para>
/// An earlier fix cleared the flag on the reservation AFTER its bind, through a raw
/// <c>setsockopt(2)</c>. That is not enough, and it is not kernel-independent. MEASURED in the
/// Linux SDK container on Docker Desktop (kernel 6.6.87.2-microsoft-standard-WSL2, .NET 10.0.16,
/// non-root, 2026-12-19), with the flags read back by <c>getsockopt(2)</c>: the reservation's
/// <c>SO_REUSEADDR</c> was 1 after the bind and 0 after the clear, <c>SO_REUSEPORT</c> 0
/// throughout, and a reuse-carrying intruder STILL bound the port. The same intruder was refused
/// <c>AddressAlreadyInUse</c> when the reservation had never carried the flag. In the same run, a
/// reservation bound without the flag and given it AFTER the bind admitted the intruder. So on
/// this kernel, a flag the owner carried AT ITS BIND keeps admitting reuse binds after it is
/// cleared, and the owner's current flag counts as well: the owner must never carry the flag.
/// INFERRED from <c>inet_csk_get_port</c> (net/ipv4/inet_connection_sock.c): the port's bind bucket
/// records a <c>fastreuse</c> state from the reuse flags of the sockets that bound it, and a
/// later bind that carries <c>SO_REUSEADDR</c> is admitted on that state alone, without the
/// per-owner conflict check that would see the cleared flag. A flag cleared after the bind
/// leaves that state behind. Whether a given kernel line consults or refreshes it differs, which
/// fits the earlier fix passing on the Ubuntu host and the GitHub runner and failing here.
/// </para>
/// <para>
/// <see cref="Reserve"/> therefore never lets the flag reach the reservation's bind. The socket is
/// created as <see cref="ProtocolType.Unspecified"/>, and <c>SystemNative_Bind</c> sets
/// <c>SO_REUSEADDR</c> only when the managed protocol is <see cref="ProtocolType.Tcp"/>. A stream
/// socket with protocol 0 is still TCP everywhere. The bucket and the owner then both record no
/// reuse, which is the case Linux has always refused: sharing needs the flag on BOTH sockets, so
/// it does not rest on how a kernel line treats a flag that changed after the bind. The managed
/// <see cref="Socket.ExclusiveAddressUse"/> property cannot do this job, because
/// <c>SystemNative_Bind</c> reasserts the flag after it. MEASURED (same container, same date): the
/// reservation reads <c>SO_REUSEADDR</c> 0 and <c>SO_REUSEPORT</c> 0 after the bind. An intruder
/// fails with <c>AddressAlreadyInUse</c> in each of three ways tried: a plain .NET bind, which
/// carries <c>SO_REUSEADDR</c>; the managed <c>ReuseAddress</c> option, which also sets
/// <c>SO_REUSEPORT</c>; and a raw <c>SO_REUSEPORT</c>. Over 200 repetitions that refusal held
/// every time, and a connect is still <c>ConnectionRefused</c>. On Windows the protocol choice
/// changes nothing, since no socket here sets <c>SO_REUSEADDR</c> and the measurement above
/// stands. On macOS (BSD semantics, not measured here), a second bind of an identical
/// address:port needs <c>SO_REUSEPORT</c> on both sockets, and the reservation carries neither
/// flag, so the intruder is refused there too.
/// </para>
/// <para>
/// The host is the IPv4 literal 127.0.0.1, not "localhost": the reservation is bound to
/// <see cref="IPAddress.Loopback"/>, so naming IPv4 keeps the reservation and the connect on one
/// stack — a dual-stack "localhost" could try ::1 first, a port nothing reserved.
/// </para>
/// <para>
/// SCOPE — what this type is for, and what it deliberately is not.  It covers one shape: a row
/// whose refused connect must rest on a port THE ROW ITSELF HOLDS, because the alternative is a
/// port in the OS's ephemeral allocation range that a stranger can be handed at any moment.  That
/// is the #461 defect, and there the reservation is the only honest answer.
/// </para>
/// <para>
/// Four neighbouring shapes look similar and are NOT this, so do not convert them on sight.  A
/// port deliberately chosen from OUTSIDE the ephemeral allocation range rests on a different and
/// sound premise — the allocator cannot hand such a port to a stranger, so no reservation is
/// needed to keep it free (MEASURED on this host, 2026-09-18: the Windows TCP dynamic range is
/// 49152 + 16384 ports, so a single-digit port sits far outside it; the range is configurable and
/// differs per platform, which is why the premise is "outside the range", not a specific number).
/// An unresolvable HOST NAME is not a port premise at all — nothing is being assumed about any
/// port, and a reservation would say nothing about name resolution.  A connection value that is
/// merely STAGED so a code path proceeds, and that nothing ever dials, has no reachability
/// premise to establish.  A port a test BINDS AND LISTENS on is likewise fine: there the test
/// owns the listener, so the port's state is established rather than assumed — and holding a
/// reservation is precisely what such a test must NOT do.
/// </para>
/// </remarks>
public sealed class DeadLoopbackEndpoint : IDisposable
{
    private readonly Socket _reservation;

    private DeadLoopbackEndpoint(Socket reservation, IPEndPoint bound)
    {
        _reservation = reservation;
        Host = bound.Address.ToString();
        Port = bound.Port;
    }

    /// <summary>
    /// The address the reservation is bound to, read back off the socket rather than restated —
    /// so a row asserting the host is absent from an observation is checking the host this run
    /// really used.
    /// </summary>
    public string Host { get; }

    /// <summary>The OS-allocated port the reservation holds.</summary>
    public int Port { get; }

    /// <summary>
    /// <see cref="Host"/> and <see cref="Port"/> as <c>host:port</c> — the form every consuming
    /// connection string embeds.  Deliberately not a URL: the consumers span HTTP, AMQP and the
    /// Redis comma-separated grammar, so each formats its own scheme around this.
    /// </summary>
    public string Authority => $"{Host}:{Port}";

    /// <summary>
    /// Whether <see cref="Dispose"/> has closed the reservation's socket handle: the proof that
    /// the port was released rather than leaked.
    /// </summary>
    /// <remarks>
    /// The kernel frees a bound port when its last handle closes, and this process holds exactly
    /// one, so the closed handle IS the release.  A consumer that wants to assert release must read
    /// this rather than re-bind <see cref="Port"/>: the number re-enters the shared ephemeral pool
    /// the moment it is released, and any other test host, outbound connection or process on the
    /// host can be handed it in the gap, so a re-bind attempt bounded at any length cannot tell
    /// that rival from a leak.
    /// </remarks>
    public bool IsReleased => _reservation.SafeHandle.IsClosed;

    /// <summary>Binds — but does not listen on — an OS-allocated loopback port.</summary>
    /// <returns>A reservation that holds the port until it is disposed.</returns>
    public static DeadLoopbackEndpoint Reserve()
    {
        // ProtocolType.Unspecified, not Tcp: a stream socket with protocol 0 is TCP on every
        // platform, but SystemNative_Bind (dotnet/runtime, pal_networking.c) forces
        // SO_REUSEADDR on only when the managed protocol is Tcp. The reservation therefore binds
        // without the flag, so no reuse-carrying bind can share its port (see the type-level
        // remarks). Do not "tidy" this back to ProtocolType.Tcp.
        var reservation = new Socket(
            AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            // Port 0: the OS picks a port it considers unused. The successful bind is the
            // evidence it was free; holding it is what keeps it that way.
            reservation.Bind(new IPEndPoint(IPAddress.Loopback, 0));

            return new DeadLoopbackEndpoint(
                reservation, (IPEndPoint)reservation.LocalEndPoint!);
        }
        catch
        {
            reservation.Dispose();
            throw;
        }
    }

    /// <summary>Releases the port. Nothing else may use it before this runs.</summary>
    public void Dispose() => _reservation.Dispose();
}

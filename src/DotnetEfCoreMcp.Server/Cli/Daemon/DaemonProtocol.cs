using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DotNetAgentSurface.Hosting;
using DotnetEfCoreMcp.Server.Updates;

namespace DotnetEfCoreMcp.Server.Cli.Daemon;

internal sealed record DaemonRequest(int Protocol, string Kind, string Identity, string[]? Arguments = null, string? WorkingDirectory = null, string? Input = null, bool Interactive = false);
internal sealed record DaemonResponse(int Protocol, string Identity, int ProcessId, int Reloads = 0, int ExitCode = 0, string Output = "", string Error = "");

internal static class DaemonProtocol
{
    internal const int Version = 1;
    internal const string RunKind = "run";
    internal const string StatusKind = "status";
    internal const string StopKind = "stop";
    internal const int NotExecuted = -1000;
    internal const string IdentityOverrideVariable = "DOTNETEFCOREMCP_DAEMON_TEST_IDENTITY";
    private const int MaxFrame = 64 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static string Identity => string.Join("|", PackageVersionProvider.GetPackageId(), PackageVersionProvider.GetPackageVersion() ?? "unknown", PackageVersionProvider.IsCliOnly ? "cli" : "server", Environment.GetEnvironmentVariable(IdentityOverrideVariable));

    internal static string PipeName(string? stateRoot, string? user = null)
    {
        var directory = Path.GetFullPath(FileAgentSession.GetSessionsDirectory(EfCoreSurface.ExecutableName, stateRoot));
        if (OperatingSystem.IsWindows()) directory = directory.ToUpperInvariant();
        user ??= Environment.UserDomainName + "\\" + Environment.UserName;
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{user.Length}:{user}|{directory.Length}:{directory}"));
        return "efcoremcp-" + Convert.ToHexStringLower(digest.AsSpan(0, 12));
    }

    internal static async Task WriteAsync<T>(Stream stream, T value, CancellationToken token)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        if (payload.Length > MaxFrame) throw new InvalidDataException("Daemon message exceeds the frame limit.");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(payload, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    internal static async Task<T> ReadAsync<T>(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > MaxFrame) throw new InvalidDataException("Invalid daemon frame length.");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(payload, JsonOptions) ?? throw new InvalidDataException("Invalid daemon message.");
    }

    // On Unix a killed daemon leaves its socket file behind and .NET neither unlinks it nor binds over it, so the first instance would fail.
    internal static void RemoveStaleSocket(string name)
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + name);
        if (!File.Exists(path)) return;
        try
        {
            using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            probe.Connect(new UnixDomainSocketEndPoint(path));
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionRefused or SocketError.AddressNotAvailable)
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        catch (SocketException)
        {
        }
    }

    internal static NamedPipeClientStream CreateClient(string name) => new(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    internal static NamedPipeServerStream CreateServer(string name, bool first) => new(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None));
}

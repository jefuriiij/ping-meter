using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace PingMeter.Network;

internal sealed record RepairStepResult(string Step, int ExitCode, bool Ok, bool RequiresRestart);

internal enum RepairOutcome
{
    Success,
    PartialFailure,
    Cancelled,
    Failed,
}

internal sealed record RepairResult(RepairOutcome Outcome, IReadOnlyList<RepairStepResult> Steps, string? Error)
{
    /// <summary>True when a step that only takes effect after a reboot (the netsh resets) succeeded.</summary>
    public bool RestartNeeded => Steps.Any(s => s.Ok && s.RequiresRestart);
}

/// <summary>Live progress of a full reset: how many steps finished, what's running now.</summary>
internal sealed record RepairProgress(int Completed, int Total, string? CurrentStep, RepairStepResult? LastResult);

/// <summary>
/// What one DNS server should be set to. <paramref name="Doh"/> null means "leave the
/// existing encryption setting alone" — the classic dialog has no DoH UI and must not
/// silently clear what the user configured elsewhere.
/// </summary>
internal sealed record DnsServerRequest(string Address, DohMode? Doh, string? Template);

/// <summary>
/// The whole DNS change, handed to the elevated helper as base64 JSON — a single argument,
/// so no quoting or ordering games on the command line.
/// </summary>
/// <param name="Ipv6InterfaceIndex">The adapter's IPv6 index; null when IPv6 is off for it, and then IPv6 DNS is left alone.</param>
/// <param name="SetIpv6">With static IPv4 servers: true sets the IPv6 servers below, false hands IPv6 DNS back to automatic.</param>
internal sealed record DnsRequest(
    int InterfaceIndex,
    string AdapterId,
    bool Automatic,
    DnsServerRequest? Primary,
    DnsServerRequest? Secondary,
    int? Ipv6InterfaceIndex = null,
    bool SetIpv6 = false,
    DnsServerRequest? Ipv6Primary = null,
    DnsServerRequest? Ipv6Secondary = null);

/// <summary>
/// One-click internet repair (the classic flushdns/release/renew/winsock/tcpip sequence).
/// The main app runs unelevated by design (taskbar embedding requires it), while most of
/// these commands need admin — so the full reset relaunches this same exe elevated in a
/// headless helper mode that runs the commands, reports each step over a named pipe, and exits.
/// A pipe, not a file in %APPDATA%: when someone else's admin account answers the permission
/// prompt, the helper runs as that account and has a different %APPDATA%.
/// </summary>
internal static class NetworkRepair
{
    public const string HelperArgument = "--network-repair";
    public const string SetDnsArgument = "--set-dns";
    public const string FlushDnsArgument = "--flush-dns";

    private const string PipePrefix = "PingMeter-";

    /// <summary>The helper's last line. Without it the helper stopped before it was done.</summary>
    private const string EndOfReport = "END";

    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(60);

    private sealed record Step(string Name, string FileName, string Arguments, bool RequiresRestart);

    // Mirrors Reset-Internet-Connection.md: run these in order, then reboot.
    private static readonly Step[] FullResetSteps =
    [
        new("Clear DNS cache", "ipconfig.exe", "/flushdns", false),
        new("Release IP address", "ipconfig.exe", "/release", false),
        new("Request new IP address", "ipconfig.exe", "/renew", false),
        new("Reset Winsock", "netsh.exe", "winsock reset", true),
        new("Reset TCP/IP stack", "netsh.exe", "int ip reset", true),
    ];

    /// <summary>
    /// Flush DNS only. Tries unelevated first; newer Windows builds refuse that ("The requested
    /// operation requires elevation", exit 1), so on failure it retries through the elevated helper.
    /// The dnsapi DnsFlushResolverCache call and Clear-DnsClientCache are no way round this: on
    /// those builds they report success unelevated but leave the cache untouched.
    /// </summary>
    public static async Task<RepairResult> RunQuickFixAsync()
    {
        int exitCode = await Task.Run(() => RunCommand("ipconfig.exe", "/flushdns", TimeSpan.FromSeconds(30)));
        if (exitCode == 0)
            return new RepairResult(RepairOutcome.Success, [new RepairStepResult("Clear DNS cache", 0, true, false)], null);

        return await RunHelperAsync(FlushDnsArgument, "The DNS helper", TimeSpan.FromMinutes(2));
    }

    /// <summary>Relaunch this exe elevated (UAC prompt) to run all five steps, reporting each as it finishes.</summary>
    public static Task<RepairResult> RunFullResetAsync(IProgress<RepairProgress>? progress = null)
    {
        int done = 0;
        return RunHelperAsync(HelperArgument, "The repair helper", FullResetSteps.Length * StepTimeout, step =>
        {
            done++;
            string? next = done < FullResetSteps.Length ? FullResetSteps[done].Name : null;
            progress?.Report(new RepairProgress(done, FullResetSteps.Length, next, step));
        });
    }

    /// <summary>
    /// Change the active adapter's IPv4 DNS (and its encryption settings) via the elevated
    /// helper. <see cref="DnsRequest.Automatic"/> means hand control back to DHCP.
    /// </summary>
    public static Task<RepairResult> RunSetDnsAsync(DnsRequest request)
    {
        string payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(request));
        return RunHelperAsync($"{SetDnsArgument} {payload}", "The DNS helper", TimeSpan.FromMinutes(2));
    }

    /// <summary>Relaunch this exe elevated with <paramref name="arguments"/> and collect the steps it reports.</summary>
    private static async Task<RepairResult> RunHelperAsync(
        string arguments, string helperName, TimeSpan timeout, Action<RepairStepResult>? onStep = null)
    {
        var steps = new List<RepairStepResult>();
        RepairResult Fail(string error) => new(RepairOutcome.Failed, steps, error);

        try
        {
            // The default pipe access lets this user and administrators in, so it also works
            // when the helper runs under another admin account.
            string pipeName = PipePrefix + Guid.NewGuid().ToString("N");
            using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.In, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            using var limit = new CancellationTokenSource();
            Task connected = pipe.WaitForConnectionAsync(limit.Token);

            using Process helper = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"{arguments} {pipeName}")
            {
                UseShellExecute = true,
                Verb = "runas",
            })!;
            limit.CancelAfter(timeout); // from here: the wait for the permission prompt doesn't count

            await Task.WhenAny(connected, helper.WaitForExitAsync(limit.Token));
            // The exit can be noticed just before the connection it made; allow for that.
            if (!connected.IsCompleted && await Task.WhenAny(connected, Task.Delay(1000, limit.Token)) != connected)
                return Fail($"{helperName} closed before it started.");
            await connected;

            using var reader = new StreamReader(pipe);
            while (await reader.ReadLineAsync(limit.Token) is { } line)
            {
                if (line == EndOfReport)
                {
                    return steps.Count == 0
                        ? Fail($"{helperName} produced no results.")
                        : new RepairResult(steps.All(s => s.Ok) ? RepairOutcome.Success : RepairOutcome.PartialFailure, steps, null);
                }
                if (JsonSerializer.Deserialize<RepairStepResult>(line) is { } step)
                {
                    steps.Add(step);
                    onStep?.Invoke(step);
                }
            }
            return Fail($"{helperName} stopped before it was done.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED: UAC declined
        {
            return new RepairResult(RepairOutcome.Cancelled, [], "Windows permission was not granted.");
        }
        catch (OperationCanceledException)
        {
            return Fail($"{helperName} did not finish in time.");
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    /// <summary>
    /// Entry point for the elevated child process (see Program.cs). No UI, no mutex: run the
    /// steps, report each one, exit. False when the arguments don't ask for a helper.
    /// </summary>
    public static bool TryRunHelper(string[] args)
    {
        if (args.Length == 0 || args[0] is not (HelperArgument or SetDnsArgument or FlushDnsArgument))
            return false;

        // Connect before changing anything: with nobody listening, nothing should happen.
        using var pipe = ConnectToApp(args[^1]);
        if (pipe is null)
            return true;

        switch (args[0])
        {
            case HelperArgument:
                foreach (var step in FullResetSteps)
                {
                    int exitCode = RunCommand(step.FileName, step.Arguments, StepTimeout);
                    Send(pipe, JsonSerializer.Serialize(new RepairStepResult(step.Name, exitCode, exitCode == 0, step.RequiresRestart)));
                }
                break;
            case SetDnsArgument:
                foreach (var result in SetDns(args[1]))
                    Send(pipe, JsonSerializer.Serialize(result));
                break;
            case FlushDnsArgument:
                Send(pipe, JsonSerializer.Serialize(RunStep("Clear DNS cache", "ipconfig.exe", "/flushdns")));
                break;
        }
        Send(pipe, EndOfReport);
        return true;
    }

    private static NamedPipeClientStream? ConnectToApp(string pipeName)
    {
        // This runs as admin, so accept only the exact kind of name the app makes, and let the
        // other end see who we are but never act as us.
        if (!pipeName.StartsWith(PipePrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(pipeName[PipePrefix.Length..], "N", out _))
            return null;
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.None, TokenImpersonationLevel.Identification);
        try
        {
            pipe.Connect(5000);
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            return null;
        }
    }

    private static void Send(NamedPipeClientStream pipe, string line)
    {
        try
        {
            pipe.Write(Encoding.UTF8.GetBytes(line + "\n"));
        }
        catch
        {
            // The app is gone. Finish anyway: stopping after "release IP" would leave the PC offline.
        }
    }

    /// <summary>
    /// The work behind "--set-dns &lt;base64 json&gt;". Everything is re-validated here: this
    /// runs with admin rights, so nothing from the payload is trusted blindly.
    /// </summary>
    private static List<RepairStepResult> SetDns(string payload)
    {
        var results = new List<RepairStepResult>();
        DnsRequest? request = null;
        try
        {
            request = JsonSerializer.Deserialize<DnsRequest>(Convert.FromBase64String(payload));
        }
        catch
        {
            // rejected below
        }

        if (request is null || request.InterfaceIndex <= 0 || !IsAdapterGuid(request.AdapterId))
            return [new RepairStepResult("Invalid arguments", -4, false, false)];

        int? v6Index = request.Ipv6InterfaceIndex is > 0 ? request.Ipv6InterfaceIndex : null;
        if (request.Automatic)
        {
            SetFamilyAutomatic(results, request.AdapterId, request.InterfaceIndex, ipv6: false);
            if (v6Index is { } i6)
                SetFamilyAutomatic(results, request.AdapterId, i6, ipv6: true);
        }
        else
        {
            var servers = ValidServers(request.Primary, request.Secondary, ipv6: false);
            var v6Servers = request.SetIpv6 ? ValidServers(request.Ipv6Primary, request.Ipv6Secondary, ipv6: true) : [];
            if (servers.Count == 0 || (request.SetIpv6 && v6Index != null && v6Servers.Count == 0))
                return [new RepairStepResult("Invalid arguments", -4, false, false)];

            SetFamilyStatic(results, request.AdapterId, request.InterfaceIndex, servers, ipv6: false);
            if (v6Index is { } i6)
            {
                if (request.SetIpv6)
                    SetFamilyStatic(results, request.AdapterId, i6, v6Servers, ipv6: true);
                else
                    SetFamilyAutomatic(results, request.AdapterId, i6, ipv6: true);
            }
        }

        results.Add(RunStep("Clear DNS cache", "ipconfig.exe", "/flushdns"));
        return results;
    }

    /// <summary>Main then backup, keeping only real addresses of the family, in Windows' own text form.</summary>
    private static List<DnsServerRequest> ValidServers(DnsServerRequest? primary, DnsServerRequest? secondary, bool ipv6) =>
        new[] { primary, secondary }
            .Where(s => s is not null && (ipv6 ? IsIPv6(s.Address) : IsIPv4(s.Address)))
            .Select(s => s! with { Address = IPAddress.Parse(s!.Address).ToString() })
            .ToList();

    /// <summary>Back to DHCP for one address family, dropping any encryption settings we may have written before.</summary>
    private static void SetFamilyAutomatic(List<RepairStepResult> results, string adapterId, int index, bool ipv6)
    {
        foreach (string server in ReadConfiguredDohServers(adapterId, ipv6))
            results.Add(SetDohRegistry(adapterId, server, DohMode.Off, null));
        results.Add(ipv6
            ? RunStep("Switch IPv6 DNS to automatic", "netsh.exe", $"interface ipv6 set dnsservers name={index} source=dhcp")
            : RunStep("Switch DNS to automatic", "netsh.exe", $"interface ipv4 set dnsservers name={index} dhcp"));
    }

    private static void SetFamilyStatic(List<RepairStepResult> results, string adapterId, int index, List<DnsServerRequest> servers, bool ipv6)
    {
        // Encryption first, then the servers. Applying the addresses last makes the
        // DNS client pick the new DoH settings up straight away.
        foreach (var server in servers)
        {
            if (server.Doh is not { } doh)
                continue; // caller didn't ask about encryption, so leave it untouched
            if (doh == DohMode.Manual && IsDohTemplate(server.Template))
            {
                results.Add(RunStep($"Register DoH template for {server.Address}", "netsh.exe",
                    $"dns add encryption server={server.Address} dohtemplate={server.Template} autoupgrade=yes udpfallback=no"));
            }
            results.Add(SetDohRegistry(adapterId, server.Address, doh, server.Template));
        }

        string family = ipv6 ? "ipv6" : "ipv4";
        string label = ipv6 ? "IPv6 DNS" : "DNS";
        results.Add(RunStep($"Set {label} to {servers[0].Address}", "netsh.exe",
            $"interface {family} set dnsservers name={index} static {servers[0].Address} primary validate=no"));
        if (servers.Count > 1)
        {
            results.Add(RunStep($"Add backup {label} {servers[1].Address}", "netsh.exe",
                $"interface {family} add dnsservers name={index} {servers[1].Address} index=2 validate=no"));
        }
    }

    /// <summary>Write (or clear) one server's DoH setting. Needs the elevation we already have.</summary>
    private static RepairStepResult SetDohRegistry(string adapterId, string server, DohMode mode, string? template)
    {
        string label = mode switch
        {
            DohMode.Automatic => $"Encrypt {server} (automatic template)",
            DohMode.Manual => $"Encrypt {server} (custom template)",
            _ => $"Turn off encryption for {server}",
        };
        try
        {
            string path = DnsInfo.DohKeyPath(adapterId, server);
            if (mode == DohMode.Off)
            {
                Registry.LocalMachine.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
                return new RepairStepResult(label, 0, true, false);
            }

            using var key = Registry.LocalMachine.CreateSubKey(path, writable: true);
            if (key is null)
                return new RepairStepResult(label, -5, false, false);
            // Windows' own encoding: 1 = built-in template, 2 = the custom one below.
            key.SetValue("DohFlags", mode == DohMode.Manual ? 2L : 1L, RegistryValueKind.QWord);
            if (mode == DohMode.Manual && IsDohTemplate(template))
                key.SetValue("DohTemplate", template!, RegistryValueKind.String);
            else
                key.DeleteValue("DohTemplate", throwOnMissingValue: false);
            return new RepairStepResult(label, 0, true, false);
        }
        catch
        {
            return new RepairStepResult(label, -5, false, false);
        }
    }

    /// <summary>Servers of one address family that currently have an encryption setting on this adapter.</summary>
    private static List<string> ReadConfiguredDohServers(string adapterId, bool ipv6)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(DnsInfo.DohFamilyKeyPath(adapterId, ipv6));
            return key?.GetSubKeyNames().ToList() ?? [];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>Adapter ids come from the OS and land in a registry path — allow only GUID text.</summary>
    private static bool IsAdapterGuid(string? value) =>
        value != null && Guid.TryParse(value.Trim('{', '}'), out _);

    /// <summary>Templates land on a command line and in the registry — require a plain https URL.</summary>
    private static bool IsDohTemplate(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        value.IndexOfAny([' ', '"', '&', '|', '<', '>', '^']) < 0;

    private static bool IsIPv4(string value) =>
        IPAddress.TryParse(value, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork;

    /// <summary>No zone ids ("%12"): they mean nothing for a DNS server and only widen the command line.</summary>
    private static bool IsIPv6(string value) =>
        !value.Contains('%') && IPAddress.TryParse(value, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6;

    private static RepairStepResult RunStep(string name, string fileName, string arguments)
    {
        int exitCode = RunCommand(fileName, arguments, StepTimeout);
        return new RepairStepResult(name, exitCode, exitCode == 0, RequiresRestart: false);
    }

    /// <summary>
    /// Full path of a Windows tool. A bare file name is looked up in this exe's own folder
    /// first, so an "ipconfig.exe" planted next to it in Downloads would run, even as admin.
    /// </summary>
    internal static string SystemTool(string fileName) => Path.Combine(Environment.SystemDirectory, fileName);

    private static int RunCommand(string fileName, string arguments, TimeSpan timeout)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(SystemTool(fileName), arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (process is null)
                return -1;
            if (!process.WaitForExit((int)timeout.TotalMilliseconds))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                }
                return -2; // timed out
            }
            return process.ExitCode;
        }
        catch
        {
            return -3; // failed to start
        }
    }
}

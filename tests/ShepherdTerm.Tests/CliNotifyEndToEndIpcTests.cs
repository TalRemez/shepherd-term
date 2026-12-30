using System.Text.Json;
using ShepherdTerm.Core.IPC;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Runs the real `sterm notify ...` code path (ShepherdTerm.Cli.Program.Main → NamedPipeClient → pipe →
/// NamedPipeServer → app-style handler → NotificationService) against an in-process server on a
/// random pipe tag. Never contacts the user's running Shepherd Term.
/// </summary>
[Collection("Console")]
public class CliNotifyEndToEndIpcTests : IDisposable
{
    private readonly string _tag = "test-" + Guid.NewGuid().ToString("N");
    private readonly NamedPipeServer _server;
    private readonly NotificationService _notifications = new();
    private readonly string? _origTag = ShepherdTerm.Cli.Program.PipeTag;

    public CliNotifyEndToEndIpcTests()
    {
        _server = new NamedPipeServer(_tag);
        // Mirrors MainViewModel.HandlePipeCommand / HandleNotifyCommand.
        _server.OnCommand = (command, args) => Task.FromResult(command switch
        {
            "NOTIFY" => Notify(args),
            "STATUS" => JsonSerializer.Serialize(new { ok = true, workspaces = 1 }, new JsonSerializerOptions { WriteIndented = true }),
            _ => JsonSerializer.Serialize(new { error = $"Unknown command: {command}" }),
        });
        _server.Start();
        ShepherdTerm.Cli.Program.PipeTag = _tag;
    }

    private Dictionary<string, string>? _lastArgs;

    private string Notify(Dictionary<string, string> args)
    {
        _lastArgs = args;
        _notifications.AddNotification(args.GetValueOrDefault("workspaceId", "ws"), args.GetValueOrDefault("surfaceId", "surface"),
            args.GetValueOrDefault("paneId"),
            args.GetValueOrDefault("title", "Terminal"), args.GetValueOrDefault("subtitle"),
            args.GetValueOrDefault("body", ""), NotificationSource.Cli,
            TeamsCardBuilder.ParseOptions(args.GetValueOrDefault("options")),
            args.GetValueOrDefault("ask") == "true");
        return JsonSerializer.Serialize(new { ok = true });
    }

    public void Dispose()
    {
        ShepherdTerm.Cli.Program.PipeTag = _origTag;
        _server.Dispose();
    }

    private static (int Code, string Out, string Err) RunMain(params string[] args)
    {
        var origOut = Console.Out;
        var origErr = Console.Error;
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            var run = Task.Run(() => ShepherdTerm.Cli.Program.Main(args));
            run.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the CLI must not deadlock");
            return (run.Result, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(origOut);
            Console.SetError(origErr);
        }
    }

    [Fact]
    public void Notify_ReachesAppHandler_AndPrintsOk()
    {
        var (code, stdout, stderr) = RunMain("notify", "--title", "X", "--body", "Y");
        stderr.Should().BeEmpty();
        code.Should().Be(0);
        stdout.Should().Contain("\"ok\":true");
        var n = _notifications.Notifications.Should().ContainSingle().Subject;
        n.Title.Should().Be("X");
        n.Body.Should().Be("Y");
        n.Source.Should().Be(NotificationSource.Cli);
    }

    [Fact]
    public void Notify_SpecialCharacters_ArriveIntact()
    {
        const string body = "don't \"quote\" me\nline2 — 世界 😀 key=value";
        var (code, _, _) = RunMain("notify", "--title=Build done", "--subtitle", "it's", "--body", body);
        code.Should().Be(0);
        var n = _notifications.Notifications.Should().ContainSingle().Subject;
        n.Title.Should().Be("Build done");
        n.Subtitle.Should().Be("it's");
        n.Body.Should().Be(body);
    }

    [Fact]
    public void Ask_FromInsideAPane_CarriesPaneIdsOptionsAndAskFlag()
    {
        var saved = new[] { "STERM_PANE_ID", "STERM_SURFACE_ID", "STERM_WORKSPACE_ID" }
            .ToDictionary(n => n, Environment.GetEnvironmentVariable);
        Environment.SetEnvironmentVariable("STERM_PANE_ID", "pane-7");
        Environment.SetEnvironmentVariable("STERM_SURFACE_ID", "surface-7");
        Environment.SetEnvironmentVariable("STERM_WORKSPACE_ID", "ws-7");
        try
        {
            var (code, _, stderr) = RunMain("ask", "--title", "Claude", "--body", "Edit file?", "--options", "Yes,Yes don't ask again,No");
            stderr.Should().BeEmpty();
            code.Should().Be(0);
        }
        finally
        {
            foreach (var (name, value) in saved)
                Environment.SetEnvironmentVariable(name, value);
        }

        _lastArgs!["ask"].Should().Be("true");
        var n = _notifications.Notifications.Should().ContainSingle().Subject;
        n.Ask.Should().BeTrue();
        n.PaneId.Should().Be("pane-7");
        n.SurfaceId.Should().Be("surface-7");
        n.WorkspaceId.Should().Be("ws-7");
        n.Options.Should().Equal("Yes", "Yes don't ask again", "No");
    }

    [Fact]
    public void Status_MultiLineJsonResponse_IsPrinted()
    {
        var (code, stdout, _) = RunMain("status");
        code.Should().Be(0);
        stdout.Should().Contain("\"workspaces\": 1");
    }

    [Fact]
    public void Notify_WhenAppNotRunning_PrintsNotRunningError()
    {
        ShepherdTerm.Cli.Program.PipeTag = "test-none-" + Guid.NewGuid().ToString("N");
        var origTimeout = ShepherdTerm.Cli.Program.TimeoutMs;
        ShepherdTerm.Cli.Program.TimeoutMs = 300;
        try
        {
            var (code, _, stderr) = RunMain("notify", "--title", "X");
            code.Should().Be(1);
            stderr.Should().Contain("Is Shepherd Term not running?").And.NotContain("canceled");
        }
        finally
        {
            ShepherdTerm.Cli.Program.TimeoutMs = origTimeout;
        }
    }
}

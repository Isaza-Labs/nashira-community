using System.Net;
using System.Net.Sockets;
using nashira_backend.Services.Net;

namespace nashira_backend.Tests.Security.Integrations;

// Extra Hybrid P0 regressions for the pinned connector: a mixed DNS answer, a lookup that
// fails or returns nothing, and a connect that may use only an address the policy allowed.
public class GrokP0MixedAnswerTests
{
    private static readonly IPAddress Public = IPAddress.Parse("203.0.113.10");
    private static readonly IPAddress PublicNext = IPAddress.Parse("203.0.113.11");

    public static IEnumerable<object[]> MixedRefusals()
    {
        string[] bad =
        [
            "127.0.0.1",
            "::1",
            "::ffff:127.0.0.1",
            "169.254.169.254",
            "::ffff:169.254.169.254",
            "64:ff9b::a9fe:a9fe",
            "224.0.0.1",
            "::ffff:224.0.0.1",
            "64:ff9b::e000:1",
            "255.255.255.255",
            "240.0.0.1",
            "::ffff:240.0.0.1",
            "64:ff9b::f000:1",
            "ff02::1",
        ];
        foreach (var allowPrivate in new[] { false, true })
            foreach (var literal in bad)
                foreach (var position in new[] { "first", "middle", "last" })
                    yield return [allowPrivate, literal, position];
    }

    [Theory]
    [MemberData(nameof(MixedRefusals))]
    public async Task GrokP0_a_mixed_answer_refuses_before_any_dial(bool allowPrivate, string badLiteral, string position)
    {
        var bad = IPAddress.Parse(badLiteral);
        IPAddress[] answers = position switch
        {
            "first" => [bad, Public, PublicNext],
            "middle" => [Public, bad, PublicNext],
            "last" => [Public, PublicNext, bad],
            _ => throw new ArgumentOutOfRangeException(nameof(position)),
        };
        var sockets = new GrokP0RecordingConnector();
        var connector = new PinnedConnector(Policy(allowPrivate), new ScriptedResolver(answers), sockets);
        const string host = "mixed.example";

        var error = await Assert.ThrowsAsync<EgressRefusedException>(async () => await connector.ConnectAsync(host, 443, default));

        var expected = EgressAddressPolicy.DenyReason(bad, allowPrivate, out _);
        Assert.NotNull(expected);
        Assert.Equal(expected, error.Reason);
        Assert.Empty(sockets.Requested);
        var text = error.ToString();
        Assert.DoesNotContain(badLiteral, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(bad.ToString(), text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Public.ToString(), text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(PublicNext.ToString(), text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(host, text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("::ffff:10.0.0.5")]
    [InlineData("64:ff9b::a00:1")]
    public async Task GrokP0_public_policy_refuses_a_private_form_mixed_with_a_public_address(string badLiteral)
    {
        var bad = IPAddress.Parse(badLiteral);
        var sockets = new GrokP0RecordingConnector();
        var connector = new PinnedConnector(
            EgressPolicy.Public, new ScriptedResolver([Public, bad]), sockets);

        var error = await Assert.ThrowsAsync<EgressRefusedException>(
            async () => await connector.ConnectAsync("private-mix.example", 80, default));

        Assert.Equal("private address", error.Reason);
        Assert.Empty(sockets.Requested);
        Assert.DoesNotContain(bad.ToString(), error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Public.ToString(), error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false, "203.0.113.10")]
    [InlineData(false, "::ffff:203.0.113.10")]
    [InlineData(false, "64:ff9b::cb00:710a")]
    [InlineData(true, "10.0.0.1")]
    [InlineData(true, "::ffff:10.0.0.5")]
    [InlineData(true, "64:ff9b::a00:1")]
    [InlineData(true, "203.0.113.10")]
    [InlineData(true, "::ffff:203.0.113.10")]
    [InlineData(true, "64:ff9b::cb00:710a")]
    public async Task GrokP0_an_allowed_answer_is_dialed_as_that_address(bool allowPrivate, string literal)
    {
        var address = IPAddress.Parse(literal);
        var sockets = new GrokP0RecordingConnector();
        var connector = new PinnedConnector(Policy(allowPrivate), new ScriptedResolver([address]), sockets);

        await connector.ConnectAsync("allowed.example", 8443, default);

        var dialed = Assert.Single(sockets.Requested);
        Assert.Equal(address, dialed.Address);
        Assert.Equal(8443, dialed.Port);
    }

    [Fact]
    public async Task GrokP0_a_public_set_dials_the_first_address_only()
    {
        var sockets = new GrokP0RecordingConnector();
        var connector = new PinnedConnector(EgressPolicy.Public, new ScriptedResolver([Public, PublicNext]), sockets);

        await connector.ConnectAsync("two-public.example", 80, default);

        var dialed = Assert.Single(sockets.Requested);
        Assert.Equal(Public, dialed.Address);
        Assert.Equal(80, dialed.Port);
    }

    [Fact]
    public async Task GrokP0_a_failed_dial_falls_through_to_the_next_judged_address()
    {
        var sockets = new GrokP0FailFirstConnector();
        var connector = new PinnedConnector(EgressPolicy.Public, new ScriptedResolver([Public, PublicNext]), sockets);

        await connector.ConnectAsync("failover.example", 80, default);

        Assert.Equal(2, sockets.Requested.Count);
        Assert.Equal(Public, sockets.Requested[0].Address);
        Assert.Equal(PublicNext, sockets.Requested[1].Address);
    }

    [Fact]
    public async Task GrokP0_a_null_or_empty_lookup_refuses_with_no_dial()
    {
        var sockets = new GrokP0RecordingConnector();

        var missing = await Assert.ThrowsAsync<EgressRefusedException>(async () =>
            await new PinnedConnector(EgressPolicy.Public, new GrokP0NullResolver(), sockets)
                .ConnectAsync("null.example", 80, default));
        var empty = await Assert.ThrowsAsync<EgressRefusedException>(async () =>
            await new PinnedConnector(EgressPolicy.Private, new ScriptedResolver(Array.Empty<IPAddress>()), sockets)
                .ConnectAsync("empty.example", 80, default));

        Assert.Equal("dns_no_answer", missing.Reason);
        Assert.Equal("dns_no_answer", empty.Reason);
        Assert.Empty(sockets.Requested);
        Assert.DoesNotContain("null.example", missing.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("empty.example", empty.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(IOException))]
    public async Task GrokP0_a_lookup_that_throws_refuses_the_connection(Type kind)
    {
        var sockets = new GrokP0RecordingConnector();
        var connector = new PinnedConnector(
            EgressPolicy.Public,
            new GrokP0ThrowingResolver(() => (Exception)Activator.CreateInstance(kind, "lookup failed")!),
            sockets);

        var error = await Assert.ThrowsAsync<EgressRefusedException>(
            async () => await connector.ConnectAsync("throw.example", 80, default));

        Assert.Equal("dns_resolution_failed", error.Reason);
        Assert.Empty(sockets.Requested);
        Assert.DoesNotContain("throw.example", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("lookup failed", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task GrokP0_cancellation_is_not_rewritten_as_a_refusal()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var sockets = new GrokP0RecordingConnector();
        var connector = new PinnedConnector(
            EgressPolicy.Public, new GrokP0ThrowingResolver(() => new OperationCanceledException()), sockets);

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await connector.ConnectAsync("cancel.example", 80, cts.Token));
        var uncancelled = await Assert.ThrowsAsync<EgressRefusedException>(
            async () => await connector.ConnectAsync("cancel.example", 80, CancellationToken.None));

        Assert.IsNotType<EgressRefusedException>(cancelled);
        Assert.Equal("dns_resolution_failed", uncancelled.Reason);
        Assert.Empty(sockets.Requested);
    }

    private static EgressPolicy Policy(bool allowPrivate) => allowPrivate ? EgressPolicy.Private : EgressPolicy.Public;
}

internal sealed class GrokP0RecordingConnector : IEgressSocketConnector
{
    public List<IPEndPoint> Requested { get; } = [];

    public ValueTask<Stream> ConnectAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        lock (Requested) Requested.Add(endpoint);
        return new ValueTask<Stream>(new MemoryStream());
    }
}

internal sealed class GrokP0FailFirstConnector : IEgressSocketConnector
{
    public List<IPEndPoint> Requested { get; } = [];

    public ValueTask<Stream> ConnectAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        lock (Requested) Requested.Add(endpoint);
        if (Requested.Count == 1)
            throw new SocketException((int)SocketError.ConnectionRefused);
        return new ValueTask<Stream>(new MemoryStream());
    }
}

internal sealed class GrokP0NullResolver : IEgressResolver
{
    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
        Task.FromResult<IPAddress[]>(null!);
}

internal sealed class GrokP0ThrowingResolver(Func<Exception> error) : IEgressResolver
{
    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
        Task.FromException<IPAddress[]>(error());
}

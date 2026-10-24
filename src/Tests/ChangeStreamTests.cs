using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Windlet.Synchroniser.Contracts;
using Windlet.Synchroniser.Services;

namespace Windlet.Synchroniser.Tests;

/// <summary>The change stream's writer refuses to start without a place for its checkpoint, rather than stall the projection later.</summary>
public class ChangeStreamTests
{
    private sealed class NoCertificate : ICertManager
    {
        public bool TryGetCertificate(Settings settings, out X509Certificate2? certificate)
        {
            certificate = null;
            return false;
        }
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    [TestCase("")]
    [TestCase("  ")]
    public void A_stream_with_no_checkpoint_stream_named_refuses_to_start(string name)
    {
        var settings = new Settings { BUS_LINK = "amqp://guest:guest@127.0.0.1:5672", EventStore_Link = "kurrentdb://127.0.0.1:2113?tls=false", ChangesPositionStreamName = name };

        Assert.Throws<InvalidOperationException>(() => new RabbitChangeStream(settings, new NoCertificate(), new Lifetime(), NullLogger<RabbitChangeStream>.Instance));
    }

    [Test]
    public void With_no_broker_the_stream_is_off_and_needs_no_checkpoint_stream()
    {
        var settings = new Settings { BUS_LINK = "", ChangesPositionStreamName = "" };

        Assert.DoesNotThrow(() => new RabbitChangeStream(settings, new NoCertificate(), new Lifetime(), NullLogger<RabbitChangeStream>.Instance));
    }
}

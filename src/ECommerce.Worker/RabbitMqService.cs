using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace ECommerce.Worker;

/// <summary>Keeps one connection open and starts again from the beginning when anything breaks.</summary>
public abstract class RabbitMqService(IOptions<RabbitMqOptions> options, ILogger logger) : BackgroundService
{
    private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(2);

    protected RabbitMqOptions Options { get; } = options.Value;

    /// <summary>Runs until the worker stops, and throws when RabbitMQ stops serving this channel.</summary>
    protected abstract Task RunAsync(IChannel channel, CancellationToken ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var factory = new ConnectionFactory { Uri = Options.Uri, AutomaticRecoveryEnabled = false };
                await using var connection = await factory.CreateConnectionAsync(GetType().Name, stoppingToken);

                // With confirms on, a publish only completes after RabbitMQ has stored the message.
                await using var channel = await connection.CreateChannelAsync(
                    new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
                    stoppingToken);

                await OrderQueues.DeclareAsync(channel, Options.RetryDelay, stoppingToken);
                await RunAsync(channel, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "{Service} stopped, starting again", GetType().Name);
            }

            await Task.Delay(RestartDelay, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}

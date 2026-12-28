using ECommerce.Core;
using ECommerce.Infrastructure;
using ECommerce.Infrastructure.Orders;

namespace ECommerce.Worker;

public static class WorkerSetup
{
    public static void AddOrderWorker(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<RabbitMqOptions>().BindConfiguration("RabbitMq").ValidateDataAnnotations().ValidateOnStart();
        builder.Services.AddInfrastructure(builder.Configuration);
        builder.Services.AddSingleton<IOrderFulfilment, LogFulfilment>();
        builder.Services.AddScoped<OrderProcessor>();
        builder.Services.AddHostedService<OutboxPublisher>();
        builder.Services.AddHostedService<OrderConsumer>();
    }
}

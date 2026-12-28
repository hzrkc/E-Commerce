using ECommerce.Worker;

var builder = Host.CreateApplicationBuilder(args);
builder.AddOrderWorker();
await builder.Build().RunAsync();

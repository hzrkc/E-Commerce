using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ECommerce.Api;

namespace ECommerce.Tests;

public sealed class AccessTests(TestApp app) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await app.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Orders_need_a_token()
    {
        var anonymous = app.Api.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/orders")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await TestApp.PostOrderAsync(anonymous, Guid.NewGuid())).StatusCode);
    }

    [Fact]
    public async Task A_user_cannot_see_the_orders_of_another_user()
    {
        var productId = await app.AddProductAsync(stock: 5);
        var owner = await app.SignInAsync();
        var other = await app.SignInAsync();
        var order = await TestApp.PlaceOrderAsync(owner, productId);

        Assert.Equal(order.Id, Assert.Single(await TestApp.ListOrdersAsync(owner)).Id);
        Assert.Empty(await TestApp.ListOrdersAsync(other));
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync($"api/orders/{order.Id}")).StatusCode);
        Assert.Equal(await DescribeAsync(other, Guid.NewGuid()), await DescribeAsync(other, order.Id));
    }

    [Fact]
    public async Task A_user_id_in_the_request_does_not_change_the_owner()
    {
        var productId = await app.AddProductAsync(stock: 5);
        var victim = await app.SignInAsync();
        var attacker = await app.SignInAsync();
        var victimId = (await app.GetOrderAsync((await TestApp.PlaceOrderAsync(victim, productId)).Id)).UserId;

        var response = await attacker.PostAsJsonAsync(
            "api/orders", new { userId = victimId, productId, quantity = 1, paymentMethod = "CreditCard" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Single(await TestApp.ListOrdersAsync(victim));
        Assert.Single(await TestApp.ListOrdersAsync(attacker));
    }

    [Fact]
    public async Task Login_fails_the_same_way_for_a_wrong_password_and_an_unknown_user()
    {
        var client = app.Api.CreateClient();
        var user = new RegisterRequest("someone", "someone@example.test", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("api/auth/register", user)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("api/auth/register", user)).StatusCode);

        var wrongPassword = await client.PostAsJsonAsync("api/auth/login", new LoginRequest(user.Username, "not the password"));
        var unknownUser = await client.PostAsJsonAsync("api/auth/login", new LoginRequest("nobody", "not the password"));

        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknownUser.StatusCode);
    }

    [Fact]
    public async Task Login_does_not_cut_a_long_password()
    {
        var client = app.Api.CreateClient();
        var password = new string('p', 72);
        (await client.PostAsJsonAsync("api/auth/register", new RegisterRequest("someone", "someone@example.test", password))).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("api/auth/login", new LoginRequest("someone", password))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("api/auth/login", new LoginRequest("someone", password + "x"))).StatusCode);
    }

    [Fact]
    public async Task A_name_that_PostgreSQL_cannot_store_is_a_bad_request()
    {
        var client = app.Api.CreateClient();
        var password = Guid.NewGuid().ToString();

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("api/auth/login", new LoginRequest("some\0one", password))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("api/auth/register", new RegisterRequest("some\0one", "a@example.test", password))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("api/auth/register", new RegisterRequest("someone", "a\0@example.test", password))).StatusCode);
    }

    /// <summary>Everything the caller can see in the answer, except the trace id.</summary>
    private static async Task<string> DescribeAsync(HttpClient client, Guid orderId)
    {
        var response = await client.GetAsync($"api/orders/{orderId}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        body.Remove("traceId");
        return body.ToJsonString();
    }
}

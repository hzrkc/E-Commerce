# E-Commerce order backend

[![CI](https://github.com/hzrkc/E-Commerce/actions/workflows/ci.yml/badge.svg)](https://github.com/hzrkc/E-Commerce/actions/workflows/ci.yml)

A small .NET 10 backend that takes orders over HTTP and processes them in the background. It is a sample project about one question: how do you accept an order without losing it, selling the same item twice, or showing it to the wrong person?

```mermaid
flowchart LR
    client([Client]) --> api[API]
    api -->|"stock + order + message,<br/>one transaction"| db[(PostgreSQL)]
    api <-->|order lists| redis[(Redis)]
    db -->|unsent messages| worker[Worker]
    worker <-->|"orders.placed"| mq[[RabbitMQ]]
    worker -->|order status| db
```

## How it works

| Problem | Solution |
| --- | --- |
| The order is saved but its message is lost | The message is saved in an outbox table in the same transaction as the order. The worker sends it and waits for RabbitMQ to confirm. |
| Two people buy the last item | One `UPDATE` checks and takes the stock. The database also refuses a negative stock. |
| The worker stops halfway | A message is acknowledged only after the order is saved, so RabbitMQ delivers it again. |
| A message arrives twice | The worker locks the order row and skips an order that is no longer pending. |
| An order keeps failing, or its provider never answers | Each attempt has 30 seconds. After 5 attempts, 10 seconds apart, the order is marked as failed, its stock goes back, and the message moves to `orders.placed.dead`. |
| Someone asks for another user's order | The user id comes only from the token. The answer is the same 404 as for an order that does not exist. |
| Redis is down | Order lists come from PostgreSQL. |

## Run it

You need Docker.

```bash
echo "JWT_SECRET_KEY=$(openssl rand -hex 32)" > .env
docker compose up --build -d
```

The API listens on http://localhost:8080 and creates two demo products. Its OpenAPI document is at `/openapi/v1.json`.

```bash
api=http://localhost:8080/api
json='Content-Type: application/json'

curl $api/products
curl -X POST $api/auth/register -H "$json" -d '{"username":"ada","email":"ada@example.com","password":"correct-horse"}'
curl -X POST $api/auth/login -H "$json" -d '{"username":"ada","password":"correct-horse"}'

# Use the token and a product id from the answers above.
curl -X POST $api/orders -H "$json" -H "Authorization: Bearer $token" \
  -d '{"productId":"'$product'","quantity":1,"paymentMethod":"CreditCard"}'
curl $api/orders -H "Authorization: Bearer $token"
```

The order starts as `Pending` and becomes `Processed` within about a second.

## Tests

You need the .NET 10 SDK and Docker. The tests start their own PostgreSQL, RabbitMQ and Redis containers and run the real API and worker against them.

```bash
dotnet test
```

They cover every row of the table above, for example 20 orders at the same moment for one item, two workers with the same message, and a worker that is stopped in the middle of an order. The retry tests use shorter waits than the real settings.

## Limits

- Payment and shipping are not real. `IOrderFulfilment` is the place for them. It can be called more than once for the same order, so it needs the order id as its idempotency key.
- An order can end as failed after an attempt did reach the provider. Real payments would need a refund step there.
- The order row stays locked while that call runs. A slow provider would need an extra "processing" step instead.
- A client that sends the same order request twice gets two orders. An idempotency key on the request would prevent that.
- There is no API for managing products, no refresh token and no login rate limit.
- Sent messages stay in the outbox table. A busy system would delete old ones.

## License

[MIT](LICENSE)

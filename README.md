# Event-driven order processing on AWS, in C#

[![CI](https://github.com/dgrabowski-dev/event-driven-orders-aws/actions/workflows/ci.yml/badge.svg)](https://github.com/dgrabowski-dev/event-driven-orders-aws/actions/workflows/ci.yml)

I built this order pipeline on API Gateway, Lambda, SQS and DynamoDB, with infrastructure as code in **C# CDK**.
My goal was that **no order is lost and no customer is charged twice**, even though SQS delivers messages
at least once, processes crash and payment providers fail.

The shop (a coffee roaster) and its data are made up.

## What I focused on

- **Exactly-once effects on an at-least-once queue:** conditional writes as a lease, a fencing token against
  stalled processors, and payment idempotency keys.
- **No dual writes:** the API's only write is to the queue.
- **Failure handling:** partial batch responses, and a dead-letter queue with alarms.
- **Resilience with evidence:** Polly retry, circuit breaker and timeout, plus built-in fault injection, with
  each failure scenario backed by an automated test.
- **One trace from request to database** across the queue, with OpenTelemetry.
- **Infrastructure tested like code:** my CDK assertion tests check the timings, least-privilege IAM, encryption
  and alarms the design depends on.

## Architecture

```mermaid
flowchart LR
    client((Client))
    subgraph aws["AWS"]
        apigw["API Gateway<br/>HTTP API, throttled"]
        api["API Lambda<br/>ASP.NET Core"]
        queue[["SQS orders queue"]]
        dlq[["Dead-letter queue<br/>after 5 receives"]]
        proc["Processor Lambda<br/>batch of 10, max 5 concurrent"]
        orders[("DynamoDB<br/>orders")]
        pay[("DynamoDB<br/>simulated payments")]
        alarms["CloudWatch alarms -> SNS"]
    end

    client -- "POST /orders<br/>Idempotency-Key" --> apigw --> api
    api -- "1 write only" --> queue
    api -- "GET /orders/{id}" --> orders
    queue --> proc
    queue -. "poison messages" .-> dlq
    proc -- "claim, complete<br/>(conditional writes)" --> orders
    proc -- "charge<br/>(idempotency key)" --> pay
    dlq -.-> alarms
```

### Processing one message

```mermaid
sequenceDiagram
    participant Q as SQS
    participant P as Processor
    participant O as Orders table
    participant G as Payment provider
    Q->>P: OrderPlaced (at least once)
    P->>O: Claim: create or take expired lease, Attempts += 1
    alt already final
        O-->>P: condition failed -> Duplicate, acknowledge
    else lease held elsewhere
        O-->>P: condition failed -> RetryLater, leave on queue
    end
    P->>G: Charge (key = order id)
    G-->>P: same result on every retry
    P->>O: Complete if Status = Processing AND Attempts = mine
    alt fencing check fails
        O-->>P: LostLease: someone else finished, acknowledge
    end
```

## API

```bash
curl -i -X POST "$API/orders/" \
  -H "Content-Type: application/json" \
  -H "Idempotency-Key: 6f1c2b4e-checkout-42" \
  -d '{"customerId":"cust-1","lines":[{"sku":"BEANS-HOUSE-250G","quantity":2}]}'
# 202 Accepted, Location: /orders/ord_...   {"orderId":"ord_...","totalPence":1700,"status":"Accepted"}

curl "$API/orders/ord_..."
# 200 {"status":"Confirmed","paymentId":"pay_...", ...}   (404 for a second or two until processed)
```

Prices always come from the server's catalogue. Orders over £250 are declined by the simulated provider.

## Running it locally (no AWS account)

You need .NET 10 and Docker.

```bash
docker compose up -d                                                   # DynamoDB Local, ElasticMQ, Aspire dashboard
dotnet run --project src/Orders.Api --launch-profile local              # API on http://localhost:5280
dotnet run --project tools/Orders.LocalProcessor --launch-profile local # stands in for Lambda's SQS trigger
```

Then send the requests above to `http://localhost:5280`. Traces, metrics and logs are in the Aspire dashboard at
http://localhost:18888, and the queues are visible at http://localhost:9325.

## Deploying to AWS

```bash
bash scripts/publish-lambdas.sh          # linux-arm64, ReadyToRun
npx aws-cdk@2 deploy -c alarmEmail=you@example.com
```

I haven't deployed it to a real AWS account yet; locally everything runs on the emulators above. Optionally add `-c adotCollectorLayerArn=<ARN for your region>` to send traces to X-Ray through the AWS Distro for
OpenTelemetry collector. The `Deploy` GitHub workflow does the same through OIDC, with no stored AWS keys, behind
an environment approval. Everything is serverless and pay-per-request, so an idle deployment costs close to
nothing. `cdk destroy` removes it all.

## Testing

| Suite | What it proves | Needs |
|-------|----------------|-------|
| `Orders.Tests` (35) | Every delivery scenario against the processing algorithm; validation and pricing; the resilience pipeline with injected faults; partial batch responses; trace propagation; the HTTP API in memory | Nothing |
| `Orders.Cdk.Tests` (9) | Lease, visibility and timeout relationships; DLQ redrive; partial batch responses enabled; least-privilege IAM for each function; encryption; alarms; throttling | Node.js |
| `Orders.IntegrationTests` | The real conditional expressions on DynamoDB Local; payment idempotency; publish and receive with trace attributes; end to end with a duplicate; poison message to DLQ; crash recovery | Docker |

CI runs all three suites, formatting checks, a vulnerable-package scan and `cdk synth` on every push.

## Known limitations

- **No authentication on the API.** My next step would be a JWT authoriser on the HTTP API, with `customerId`
  taken from the token rather than the body.
- **Reused Idempotency-Key with a different order** is detected only by the processor, which logs a conflict.
  The client still gets `202`.
- **Circuit-breaker state is per Lambda instance.**
- **The payment provider is simulated.** It is idempotent like real providers, but has no network or latency.
- **Metrics leave Lambda only through the ADOT collector.** I'd consider CloudWatch Embedded Metric Format to avoid the layer.
- **No stock reservation.** A real order flow would reserve stock and release it on decline, probably as a saga.

## What I would change at larger scale

- Move to the outbox pattern with DynamoDB Streams if clients need to read orders immediately.
- Process messages concurrently within a batch, and record links rather than parent spans.
- Add a step for orders that exhaust their retries in `Processing`, to reconcile them with the payment
  provider's records before anyone redrives them.

## Built with

.NET 10 · ASP.NET Core minimal APIs · AWS Lambda (ARM64) · API Gateway HTTP API · SQS · DynamoDB · AWS CDK (C#) ·
Polly v8 · OpenTelemetry · xUnit v3 · Testcontainers · GitHub Actions

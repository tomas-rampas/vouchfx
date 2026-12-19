---
date: 2026-12-19
authors:
  - tomas-rampas
categories:
  - Aspire
---

# A screen full of exceptions, and a green run

I ran the `orders-dotnet` sample today and got a few hundred lines of stack traces. PostgreSQL dropping connections. Kafka reporting that all brokers were down. A database that "does not exist".

Then, at the bottom: five steps passed, exit code 0.

<!-- more -->

My first reaction was that it doesn't work. My second was that a green result on top of that much red makes no sense. Both were wrong, and the reason is worth writing down, because anyone who runs a suite for the first time will see the same thing.

## What the screen showed

This is the shape of it, cut down a lot:

```text
fail: Microsoft.Extensions.Diagnostics.HealthChecks.DefaultHealthCheckService[103]
      Health check ordersdb_check with status Unhealthy completed after 136.2149ms
      Npgsql.NpgsqlException (0x80004005): Exception while reading from stream
       ---> System.Net.Sockets.SocketException (10053): An established connection was aborted
%3|ERROR|rdkafka#producer-1| 1/1 brokers are down
fail: Microsoft.Extensions.Diagnostics.HealthChecks.DefaultHealthCheckService[103]
      Health check ordersdbdb_check with status Unhealthy
      Npgsql.PostgresException (0x80004005): 3D000: database "ordersdbdb" does not exist
...
Scenario 'orders-end-to-end' started
  step 'place-order': PASS (226 ms)
  step 'assert-order-row': PASS (11 ms)
  step 'assert-order-event': PASS (167 ms)
  step 'assert-webhook-callback': PASS (3 ms)
  step 'refetch-order': PASS (28 ms)
Scenario 'orders-end-to-end': PASS  (pass=5 fail=0 envError=0 inconclusive=0 total=2536 ms)
```

Every start-up error sits above the line `Scenario 'orders-end-to-end' started`. That line is the whole story.

## Knocking on a door that isn't open yet

A container that is running is not a container that is ready. PostgreSQL's process starts, and for a few seconds after that it still won't take a connection. Kafka is the same.

So the engine knocks. It asks each dependency "are you ready?" over and over, and it doesn't start the first step until every one of them says yes. In my run that took about three seconds.

Every "no" in those three seconds is a failed connection. A failed connection in .NET is an exception. And the health-check service logs each failed check as an error, usually with the stack trace. The Kafka client adds lines of its own.

That's all the red was. A few dozen knocks, each answered with "not yet", each printed as if something had broken.

The odd-looking `database "ordersdbdb" does not exist` is the same thing one step later: the server was up, and the database inside it hadn't been created yet. The doubled name isn't a typo: the engine names the database after the dependency plus `db`, so `ordersdb` gets `ordersdbdb`. The next knock got through.

## The proof is in the same output

I didn't have to take this on trust. Two lines settle it.

`step 'assert-order-row': PASS (11 ms)` runs a query against that PostgreSQL database and finds the order. No connection, no pass.

`step 'assert-order-event': PASS (167 ms)` reads the order's event off the Kafka topic. No broker, no pass.

There's a third hint after the run was over. A Kafka client logged that it had been disconnected `after 7837ms in state UP`. The broker had been reachable for nearly eight seconds, and the client only lost it because the engine was taking the containers down.

Red before the scenario starts, green while it runs, a little more red while everything is removed. The test never ran against something that wasn't there.

## I thought Compose did this better

It doesn't. It does the same thing and keeps quiet about it.

Docker runs your healthcheck command again and again, and with `depends_on` and `condition: service_healthy` Compose waits until it reports healthy. The early attempts fail there too. Docker even has a `start_period` so those failures don't count against the container. It files the results away, and you can read the most recent ones back:

```bash
docker inspect --format "{{json .State.Health.Log}}" <container>
```

Kubernetes readiness and startup probes poll the same way, and `kubectl describe pod` lists their early failures as events. Most "wait until it's ready" mechanisms are polling underneath, and polling means early failures. They are expected, and they are information, not errors.

## What I'd actually fault

The waiting is right. The way vouchfx shows the waiting is not.

A "not ready yet" during start-up and a database that dies in the middle of a test are very different events, and today they look identical on the console. The first should be one calm line per dependency. The second should be loud. If a dependency never becomes ready, the last error it gave is exactly what I want to see, once.

That's a change to how the engine reports start-up, and it's one I want to make.

Until then, read a run from the bottom. The verdict lines are what count, one per scenario.

- `PASS` means every step in that scenario passed.
- `FAIL` means a step's check failed.
- `ENV_ERROR` means the environment let the test down. A dependency that never became ready ends here.
- `INCONCLUSIVE` means the engine couldn't decide, usually because a step timed out.

An ordinary `ENV_ERROR` or `INCONCLUSIVE` can still exit 0 unless you pass `--fail-on-env-error` or `--fail-on-inconclusive`. So don't stop at the exit code.

If every verdict is `PASS` and the red sits above `Scenario ... started`, the engine was knocking, and the door opened.

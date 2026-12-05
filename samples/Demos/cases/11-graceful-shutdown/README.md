# 11 - graceful-shutdown

Status: implemented; broker smoke test pending.

Purpose: demonstrate cooperative shutdown, in-flight drain and drain timeout behavior for `MapQueue`.

Command:

```bash
dotnet run --project samples/Demos/src/DemoHost -- 11-graceful-shutdown
```

Optional environment:

```bash
AMQP_URI=amqp://guest:guest@localhost:5672/
ORAGON_DEMO_PREFIX=oragon.demo
```

Broker helper:

```bash
docker compose -f samples/Demos/docker-compose.yml up -d
```

Initial conditions:

- RabbitMQ is running.
- Queues `{ORAGON_DEMO_PREFIX}.11.cooperative` and `{ORAGON_DEMO_PREFIX}.11.timeout` are absent or can be safely redeclared.
- Both consumers are configured with `WithGracefulShutdown`.
- The runner declares and purges both queues inside `WithTopology`.

Scenarios:

- Cooperative path:
  - handler receives `CancellationToken`;
  - handler starts a long delay with that token;
  - runner calls `host.StopAsync()`;
  - `CancelContextTokenOnStop=true` cancels the handler token;
  - handler exits before `DrainTimeout`;
  - drain completes.
- Timeout path:
  - handler intentionally ignores the token by using `CancellationToken.None`;
  - runner calls `host.StopAsync()`;
  - `WaitForInFlightMessages=true` waits only until `DrainTimeout`;
  - after the budget expires the handler is abandoned and `StopAsync` returns while the handler is still running (nothing is settled after the budget: no failure policy runs);
  - the runner then disposes the host (which closes the channel, bounded by a close reserve, since `StopAsync` leaves it open); the handler's late ack fails and the broker redelivers the message (at-least-once), so the timeout queue ends with the message ready again (`ready=1`), not empty.

Configured options:

```csharp
.WithGracefulShutdown(options =>
{
    options.CancelContextTokenOnStop = true;
    options.WaitForInFlightMessages = true;
    options.DrainTimeout = TimeSpan.FromSeconds(2);
});
```

The timeout scenario uses the same flags with `DrainTimeout = 200ms`.

Acceptance:

- The command exits with code `0`.
- The output contains `Demo 11 succeeded.`
- The output contains `Cooperative canceled: True`.
- The output contains `Timeout handler was still running after StopAsync: True`.
- The cooperative queue ends with `ready=0`; the timeout queue ends with the redelivered message (`ready=1`) because the abandoned handler could not ack.
- README shows how to trigger shutdown.
- Logs show drain completed and timeout paths.

Manual Ctrl+C/SIGTERM check:

1. Start the broker with the compose command above.
2. Run the case command.
3. While handlers are active, press Ctrl+C or send SIGTERM to the process.
4. Confirm the cooperative handler observes cancellation and the timeout path logs a drain timeout.

Behavior added to the demo suite:

- `11-graceful-shutdown` is an executable runner.
- The runner turns graceful shutdown into an automated `StopAsync` scenario instead of requiring only manual Ctrl+C.
- The runner documents that the library cancels and waits, but does not force-complete a handler that ignores cancellation: after `DrainTimeout` the handler is abandoned, the channel is closed and the message is redelivered.
- Deliveries received by the client but not yet handed to the handler do not run after the stop and return to the queue when the channel closes.
- `DrainTimeout` is the shutdown budget for `BasicCancel` and the wait for handlers; the channel close is bounded by a separate close reserve (20% of the budget, at least 1s, at most half), added on top of `DrainTimeout` in `MapQueue`. Without `WithGracefulShutdown` a 30 second budget still applies.
- `StopAsync` always waits for the admitted handlers (up to the budget or the host timeout), because the DI container disposes the connection and singletons before `ConsumerServer`. `DisposeAsync` only cancels the handler token and closes the channel.
- The handler token and the settlement use separate tokens: a handler that finishes within the budget acks normally, even during the dispose. After the budget nothing is settled and the message returns to the queue on the channel close.
- An async handler that blocks before its first `await` (`.Result`, `Thread.Sleep`) cannot be abandoned by the budget and can freeze the connection at shutdown. The body (`Request.Body`) is a pooled copy valid only until the end of the processing.

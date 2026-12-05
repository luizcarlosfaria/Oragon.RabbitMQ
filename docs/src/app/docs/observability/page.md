---
title: Observability
nextjs:
  metadata:
    title: Observability
    description: Observe consumers, failures, and dynamic queue cycles.
---

Operational visibility should include both broker metrics and application-level outcomes. {% .lead %}

---

## Recommended signals

- deliveries received, acked, nacked, and rejected;
- handler duration and exceptions;
- result execution failures;
- dynamic queue stop status;
- initial and remaining ready message count;
- idle timeout and max duration stops;
- publish failures before ACK.

## Shutdown log events

| Source | EventId | Level | Meaning |
| --- | --- | --- | --- |
| `QueueConsumer` | 16 | Debug | Delivery not admitted after the stop; returned by the channel close |
| `QueueConsumer` | 17 | Warning | Handler abandoned after the shutdown budget expired |
| `QueueConsumer` | 18 | Warning | Closing the channel with handlers still running (shutdown budget or host shutdown timeout expired); they are abandoned and their messages return to the queue |
| `QueueConsumer` | 19 | Warning | Failure while closing the channel |
| `QueueConsumer` | 20 | Information | Processing canceled by the consumer shutdown; the delivery is left unsettled and returns to the queue on channel close |
| `QueueConsumer` | 21 | Information | The consumer could not be canceled because the channel or connection was already closed; the broker already canceled it |
| `QueueConsumer` | 22 | Warning | The channel close did not complete within the close reserve and continues in the background; unsettled deliveries return when the broker processes it |
| `ConsumerServer` | 3 | Error | A consumer failed to stop |

Use RabbitMQ management for queue depth and connection state, and application telemetry for handler and domain outcomes.

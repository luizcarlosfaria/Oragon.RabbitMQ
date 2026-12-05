---
name: concurrency-review
description: Checklist and routing for any change touching src/Oragon.RabbitMQ/Consumer/ (QueueConsumer, DynamicQueueConsumer, ConsumerServer, graceful shutdown, semaphores, CTS). Use before implementing or reviewing concurrency-sensitive code.
---

# Concurrency Review — Consumer Pipeline

## Passo 0 (obrigatório)

Leia `.claude/agent-memory/dotnet-messaging-reviewer/known-issues.md` antes de tocar em qualquer arquivo de `src/Oragon.RabbitMQ/Consumer/`. Ele registra races reais já encontradas.

## Invariantes do projeto (não negociáveis)

1. **Ack/nack exatamente uma vez** por delivery — nunca perder, nunca duplicar settlement.
2. **Drain limitado por orçamento**: o stop espera os handlers admitidos até o orçamento (`DrainTimeout`/30s no MapQueue; `ShutdownBudget` no dinâmico). Estourou → o handler é **abandonado** (o callback do dispatcher retorna), o canal fecha mesmo assim e o broker devolve as não-ack. Depois do abort, **nada é liquidado**.
   - A espera fica no `StopAsync`, nunca no `DisposeAsync`: o MS DI descarta a conexão e os singletons ANTES do `ConsumerServer`.
   - Entregas que chegam depois da parada não são processadas nem liquidadas; o close devolve em massa.
3. **Ordem de encerramento**: fechar admissão → basic.cancel (limitado só pelo orçamento, nunca pelo token do host) → esperar → cancelar token do handler/abort → `CloseAsync` limitado pela reserva de close (`BoundedChannelClose`) → dispose. Nunca `Dispose()` síncrono de canal aberto.
4. **Semáforo liberado em todo caminho de exceção** — todo `WaitAsync` tem um `Release` garantido em `finally` ou equivalente provado.
5. **Check-then-act é suspeito por padrão** — especialmente sobre `completion.Task.IsCompleted` e contadores lidos com `Volatile.Read`.
6. **Dois tokens distintos** (MapQueue e dinâmico): o **handler** é cancelado por stop (`CancelContextTokenOnStop`)/dispose/orçamento; a **liquidação** usa só o token do orçamento (abort). Um handler que termina dentro do prazo dá ack mesmo durante o dispose.
7. **RabbitMQ.Client 7.x**: (a) um callback de consumer preso congela a conexão inteira no close-ok — o callback nunca espera trabalho sem limite (`WaitAsync(abort)`); (b) depois de `await CloseAsync`, faça yield explícito (`await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding | ...)`) — `ForceYielding` na própria task pendente é no-op.
8. **OCE do nosso shutdown não é falha**: deixa a mensagem sem liquidar (`ConsumerDescriptor.ResolveProcessFailure`), nunca `WhenProcessFail`/DLQ.

Detalhes e interleavings provados: `.claude/agent-memory/concurrency-specialist/`.

## Matriz de decisão (roteamento por custo)

| Tipo de mudança | Rota |
|---|---|
| Superfície: rename, docs, log message, XML doc | `dotnet-implementer` ou inline |
| Caminho de sincronização, shutdown, stop rules, contadores, semáforo, CTS | **OBRIGATÓRIO: agente `concurrency-specialist`** (análise antes de implementar) |
| Pós-implementação de qualquer mudança em Consumer/ | Review com `dotnet-messaging-reviewer` |
| Execução de testes de validação | `ci-runner` |
| Reproduzir/diagnosticar travamento ou race contra broker real | `concurrency-specialist` roda os integrados **filtrados** (`--blame-hang`, dump) |

## Regras de entrega

- Todo fix de race exige a descrição do interleaving no commit message.
- Teste de regressão determinístico quando viável; senão, cenário descrito para teste integrado.
- Arquivos críticos: `Consumer/QueueConsumer.cs`, `Consumer/DynamicQueues/DynamicQueueConsumer.cs`, `Consumer/ConsumerServer.cs`, `Abstractions/Consumer/DynamicQueues/IAmqpConcurrencyGate.cs`.

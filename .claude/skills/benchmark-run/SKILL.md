---
name: benchmark-run
description: Run and compare BenchmarkDotNet benchmarks for Oragon.RabbitMQ. Use when asked to measure performance or validate a performance-sensitive change.
---

# Benchmark Run

## Regra de roteamento

**Execução sempre via agente `ci-runner`.** Benchmarks são demorados e o log de warmup polui muito o contexto. Peça ao ci-runner só a tabela comparativa (Mean/Error/Allocated antes × depois).

## Custo — nunca rode a suíte inteira por padrão

- A suíte completa tem **173 benchmarks**, cerca de **2h30 por lado** (≈5h para comparar antes × depois). A maior parte (variantes `Native*`, `ConcurrencyScaling` com 64 combinações) não exercita a biblioteca.
- **Subconjunto padrão** (29 benchmarks, ~35 min por lado), que cobre o hot path do `MapQueue`:

```bash
dotnet run -c Release --framework net10.0 --project ./benchmarks/Oragon.RabbitMQ.Benchmarks/ -- \
  --filter '*AllocationBenchmark.Oragon_Allocations*' '*ThroughputBenchmark.Oragon_NoOpHandler*' '*LatencyBenchmark.Oragon_SingleMessage*'
```

- `--framework` é obrigatório: o projeto é multi-target e `dotnet run` falha sem ele.
- O handler do `Oragon_NoOpHandler` é `async`. O caminho de handler síncrono (thread pool) não é medido por esse subconjunto; inclua `*ThroughputBenchmark.Oragon_CpuBoundHandler*` se a mudança mexer nele.

## Comparação antes × depois — sempre em sequência imediata

O ambiente (WSL2 + Docker) tem **drift de até ~20% entre janelas de horas**. Em 2026-12-04, o mesmo código antigo deu 26 ms numa janela e 31 ms em outra. Um baseline reaproveitado de outra janela produz regressões falsas.

1. **Baseline**: `git worktree add --detach <scratchpad>/bench-baseline HEAD` (ou o commit de referência). Rode o subconjunto ali.
2. **Candidato**: rode logo em seguida, com o mesmo comando. Se o código vai continuar sendo editado durante a medição, meça um **snapshot** fora do repositório: `git ls-files -co --exclude-standard -z | rsync -a --from0 --files-from=- ./ <scratchpad>/bench-current/`.
3. **Nada mais rodando** durante a medição: nenhum build, teste ou outro agente compilando.
4. Copie `BenchmarkDotNet.Artifacts/results/*-report-github.md` de cada lado para o scratchpad e compare.
5. Remova a worktree e o snapshot no final.

## Cuidados

- `BenchmarkDotNet.Artifacts/results/` (na raiz e em `benchmarks/Oragon.RabbitMQ.Benchmarks/`) tem arquivos **versionados no git**. Não apague sem restaurar depois com `git checkout`. Prefira copiar os resultados novos e limpar só o que a execução criou.
- No RabbitMQ 4, filas não-duráveis e não-exclusivas são recusadas (`541 transient_nonexcl_queues`). O fixture usa `durable: true`; mantenha assim em benchmarks novos.
- Uma exceção `DockerContainerNotFoundException` no teardown pode deixar um caso como NA. Repita só esse caso se for relevante.

## Interpretação

- "Error" do BenchmarkDotNet é a metade do IC de 99,9%. Uma diferença de Mean dentro da soma dos dois Errors, ou abaixo de ~3%, é ruído.
- **Sinal de drift**: casos que a mudança não deveria afetar (por exemplo prefetch 1, dominado pela rede) melhoram ou pioram junto. Nesse caso, remeça em sequência antes de concluir qualquer coisa.
- `Allocated` é determinístico: qualquer aumento no hot path é real e precisa de justificativa. Divida o delta pelo número de mensagens para ter o custo por mensagem.
- Regra do projeto: mudanças em hot path (`Consumer/QueueConsumer.cs`, `Consumer/Dispatch/`, result handlers, serializers) pedem benchmark antes/depois no PR.

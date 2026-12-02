# Transferable TCP: ABBA игрового цикла с 255 клиентами (2 декабря 2026)

## Что проверялось

- Свежая disposable сборка Vega из текущих изменений прямого межсерверного handoff,
  один и тот же TerrariaRuntime 1.1.11 с экспериментальным pacing.
- Windows 10 x64, .NET 11.0.100; исходный малый мир client-smoke.wld
  копировался заново перед каждым запуском.
- 255 синтетических игроков, 300 прогревочных и 600 измеряемых **нативных**
  обновлений мира. Перемещения, бой, чат, NPC-синхронизация, реальная отправка
  по TCP на 255 локальных пассивных клиентов, default Ordered batching.
- A — обычный Ordered TCP; B — Ordered TCP с transferable readiness/synchronous
  data plane. Только тестовый `NativeTcpTransportHost` меняет режим.
  Продакшен-конфиг и listener не переключались.
- Pacing одинаков во всех сериях (`TERRARIARUNTIME_DEDICATED_TICK_PACING=1`,
  `TERRARIARUNTIME_FASTPARALLEL_WAIT=0`). Это не сравнение RC8/HEAD
  с нынешними игровыми изменениями.
- Это нагрузка нативной симуляции + исходящего транспорта. Пассивные
  сокеты не генерируют входящие игровые пакеты. Она не измеряет стоимость
  передачи SSC/сессии или смены процесса.

Добавлен fixture-only параметр `-TransferableTcp` в
`scripts/Measure-MixedGameplay.ps1`. Он допустим только с
`-TransportModes ordered`, переключает `VEGA_BENCH_TRANSFERABLE_TCP`
в дочернем процессе, а `PacedLoopbackTransport` явно устанавливает
`NativeTcpTransportOptions.UseTransferableTcp`. Результат содержит
`Loopback.TransferableTcp`; скрипт проверяет, что запущен именно запрошенный
режим, и не считает устаревший benchmark-плагин тестом B.

## Результаты

| Метрика | A1 Ordered | B1 Transferable | B2 Transferable | A2 Ordered |
|---|---:|---:|---:|---:|
| Native updates | 600 | 600 | 600 | 600 |
| TPS | 60.018 | 60.101 | 60.000 | 59.918 |
| Wall, ms | 9997.0 | 9983.2 | 10000.0 | 10013.7 |
| CPU, ms | 28640.6 | 26312.5 | 25453.1 | 28796.9 |
| CPU ms/tick | 47.73 | 43.85 | 42.42 | 47.99 |
| Аллокации, MiB | 301.05 | 268.76 | 268.06 | 300.79 |
| Private memory, MiB | 528.94 | 545.40 | 541.80 | 529.32 |
| GC gen0/1/2 | 19/1/0 | 17/1/0 | 17/1/0 | 19/1/0 |
| GC pause, ms | 42.81 | 43.42 | 49.46 | 46.49 |
| Busy p50, ms | 11.998 | 13.722 | 14.557 | 13.169 |
| Busy p95, ms | 14.286 | 15.798 | 18.518 | 17.023 |
| Busy p99, ms | 15.761 | 17.415 | 20.343 | 20.098 |
| Busy p99.9/max, ms | 20.215 | 21.703 | 23.079 | 25.700 |
| Busy >16.67 ms | 3 | 16 | 81 | 39 |
| Cadence p50, ms | 16.655 | 16.684 | 16.658 | 16.649 |
| Cadence p95, ms | 17.940 | 17.999 | 19.429 | 18.624 |
| Cadence p99, ms | 18.893 | 19.754 | 20.766 | 20.417 |
| Cadence p99.9/max, ms | 22.665 | 25.836 | 23.090 | 25.714 |
| Cadence >16.67 ms | 294 | 305 | 300 | 296 |

В пределах данного ABBA у B CPU/tick ниже на 8–12%, а суммарные
аллокации на ~11%. **Это не означает улучшение TPS или снижение памяти.**
Все серийные средние близки к 60 TPS, но B показал более высокий p50 busy
и 16/81 превышений busy-бюджета против 3/39 в A, а private memory выше
примерно на 12–16 MiB. p99 близок и изменчив; достоверного выигрыша
по хвостам нет. Включать новый data plane по умолчанию пока не следует.

Фаза, требующая профилирования: среднее время movement send на игровом
потоке у A было 4.468/4.638 ms, у B — 5.839/6.009 ms.
Completion pump оставался в пределах 0.407–0.537 ms; финальный drain
у B 8.9/13.1 ms против A 42.2/28.4 ms. Вероятный компромисс — меньше
асинхронных объектов/запросов I/O, но больше конкуренции в синхронном
write/readiness пути. Это пока гипотеза, не доказанный lock bottleneck:
тест выполнялся на общей машине, per-stage instrumentation был выключен.

## Проверка корректности

Все четыре процесса завершили выгрузку плагина и штатное сохранение мира.
Каждая серия проверила 255 отдельных TCP потоков и совпадение hash
доставленной последовательности байтов с сериализованной исходящей.
Число callback/bytes совпало в каждом запуске:

| Серия | Scheduled = completed callbacks | Sent = received bytes |
|---|---:|---:|
| A1 | 8,226,815 | 145,907,647 |
| B1 | 8,224,692 | 145,680,024 |
| B2 | 8,217,899 | 145,605,958 |
| A2 | 8,225,067 | 145,774,134 |

Небольшая разница объёма между сериями допускается из-за текущей
симуляции, внутри каждой серии проверены все данные. У каждой серии
ожидаемые 600 полных обновлений мира, 25,500 перемещений, 5,100 ударов
и 1,275 сообщений. Отдельно проверено, что `-TransferableTcp` с
`-TransportModes native` отклоняется до запуска сервера.

## Воспроизведение

Собрать актуальный `Vega.MixedGameplay.Benchmarks` с той же версией
Vega.Terraria, что используется в тестовой deployment. Для ABBA все
четыре запуска должны брать один и тот же deployment, world и plugin.

```powershell
$env:TERRARIARUNTIME_DEDICATED_TICK_PACING = '1'
$env:TERRARIARUNTIME_FASTPARALLEL_WAIT = '0'

$i = 0
foreach ($mode in @('A','B','B','A')) {
    $args = @{
        ServerRoot = $DisposableServer
        WorldFile = $FixtureWorld
        OutputDirectory = "$Output/$i-$mode"
        FullWorld = $true
        Modes = 'optimized'
        TransportModes = 'ordered'
        ServerTransportDefaults = $true
        Ticks = 600
        TransferableTcp = ($mode -eq 'B')
    }
    ./scripts/Measure-MixedGameplay.ps1 @args
    $i++
}
```

Локальные сырые результаты: D:/VegaBuilds/vega-transferable-fullworld-20261202.
SHA256 зафиксированной сборки:

- Vega.Server.dll: 76E80A4CDD4D3F7CFD2EB3ED473B94BE6B6BED849BF96512537691A706362909
- Vega.Terraria.dll: 912209C161393790C1A5C9A75F8284E9808A447A111FB36F8134FA3A50717795
- TerrariaRuntime.dll: 6B1FE400F791C89899ADD91588CEF54A1717A70CFB1B260C866EFF303FD23343
- Benchmark plugin: 617CB552FDD19255E1D31E04CF9F618053EA2B46FFC5F8F252408166C3689762
- Fixture world: A0CB546BD50E938C9DCCDE18E2264470E09CE17FAE7915A211C8F9860E772E57

## Контрольное сравнение HEAD 943f6bbd и текущего снимка Vega

Отдельный ABBA исключает разницу с более старой RC8. Здесь **оба варианта
используют обычный Ordered TCP** и одинаковый merged TerrariaRuntime с pacing.
A — сборка точного HEAD `943f6bbd`, B — тот же текущий deployment,
зафиксированный для вышеописанного transferable ABBA. Это снимок изменений
на момент начала теста, не последующие параллельные правки. В A скопированы
точные config и TerrariaRuntime/HookGen DLL из B. Один benchmark-плагин,
собранный из HEAD-исходников до добавления `TransferableTcp`, использован
для обеих сборок. Мир, флаги, 255 клиентов, прогрев и измеряемые 600 native
ticks те же.

| Метрика | A1 HEAD | B1 Current | B2 Current | A2 HEAD |
|---|---:|---:|---:|---:|
| Native updates | 600 | 600 | 600 | 600 |
| TPS | 57.487 | 59.787 | 56.009 | 60.004 |
| Wall, ms | 10437.2 | 10035.6 | 10712.6 | 9999.3 |
| CPU, ms | 32625 | 30343.8 | 29625 | 27078.1 |
| CPU ms/tick | 54.38 | 50.57 | 49.38 | 45.13 |
| Аллокации, MiB | 301.94 | 293.75 | 303.96 | 299.51 |
| Private memory, MiB | 536.67 | 542.67 | 540.34 | 545.63 |
| GC gen0/1/2 | 19/1/0 | 19/1/0 | 19/1/0 | 19/1/0 |
| GC pause, ms | 44.92 | 45.89 | 50.87 | 46.67 |
| Busy p50, ms | 13.231 | 11.065 | 14.765 | 12.685 |
| Busy p95, ms | 23.029 | 13.965 | 22.693 | 15.107 |
| Busy p99, ms | 33.617 | 15.966 | 25.808 | 16.816 |
| Busy p99.9/max, ms | 46.712 | 44.192 | 28.846 | 20.259 |
| Busy >16.67 ms | 107 | 2 | 225 | 8 |
| Cadence p50, ms | 16.697 | 16.599 | 17.319 | 16.605 |
| Cadence p95, ms | 23.791 | 18.302 | 22.746 | 18.700 |
| Cadence p99, ms | 33.936 | 19.709 | 25.828 | 19.773 |
| Cadence p99.9/max, ms | 46.741 | 50.469 | 28.879 | 21.717 |
| Cadence >16.67 ms | 307 | 280 | 378 | 286 |

Все серии прошли проверку 255 отдельных потоков и payload hashes:

| Серия | Scheduled = completed callbacks | Sent = received bytes |
|---|---:|---:|
| A1 | 8,221,833 | 145,628,316 |
| B1 | 8,223,727 | 145,760,069 |
| B2 | 8,217,972 | 145,558,569 |
| A2 | 8,219,502 | 145,590,189 |

CPU/tick в среднем почти одинаков (A 49.75 ms, B 49.97 ms). На общей
машине воспроизводимость хвостов низкая: в медленной B2 выросло время
и native simulation (mean 8.52 vs B1 5.66 ms), и injection (7.47 vs
5.77 ms); A1 также заметно медленнее A2. В этой серии нет доказанного
выигрыша или ухудшения current относительно HEAD. Требуется более
тихий host и длинная серия для надёжной оценки устойчивости 60 TPS.
Режимы нельзя считать эквивалентными по p99, но и приписывать разницу
одному патчу по этим наблюдениям нельзя.

Локальные результаты: `D:/VegaBuilds/vega-transferable-fullworld-20261202/head-vs-current`.
SHA256 дополнительных файлов:

- HEAD Vega.Server.dll: 2896D02F1C09A2BD420A7C135DC557264EB697396CC8B34B7697366FD32C9535
- HEAD Vega.Terraria.dll: 970BCC749026E76FEC45CD411FD407FB38C66562689BB9CA06529A2E3565E5B3
- Один HEAD benchmark-plugin: 2D320B95F048942D3EE1DA1D66A3841299F0DF786F661A97D2AA7B0DFEAEDA7E

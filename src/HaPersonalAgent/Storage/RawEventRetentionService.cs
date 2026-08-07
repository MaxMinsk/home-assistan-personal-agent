using HaPersonalAgent.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HaPersonalAgent.Storage;

/// <summary>
/// What: фоновая чистка сырого журнала диалога (raw_events) по настроенной политике хранения.
/// Зачем: HPA-061 — таблица append-only и до сих пор не чистилась вообще, а база лежит в /data, часто на
/// SD-карте домашнего сервера. При этом журнал — полный транскрипт и источник истины для будущей пересборки
/// памяти, поэтому политика по умолчанию ВЫКЛЮЧЕНА (raw_event_retention_days = 0 = хранить бессрочно):
/// молчаливое удаление истории хуже, чем рост таблицы.
/// Как: раз в сутки (и один раз на старте) удаляет события старше N дней и пишет в лог, сколько удалил.
/// Best-effort: сбой чистки никогда не должен ронять хост.
/// </summary>
public sealed class RawEventRetentionService : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromHours(24);

    private readonly AgentStateRepository _repository;
    private readonly IOptions<AgentOptions> _options;
    private readonly ILogger<RawEventRetentionService> _logger;

    public RawEventRetentionService(
        AgentStateRepository repository,
        IOptions<AgentOptions> options,
        ILogger<RawEventRetentionService> logger)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(options);

        _repository = repository;
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await SweepOnceAsync(stoppingToken);

            try
            {
                await Task.Delay(SweepInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Один проход чистки. Открыт для тестов, чтобы не поднимать хост. Никогда не бросает.</summary>
    internal async Task SweepOnceAsync(CancellationToken cancellationToken)
    {
        var retentionDays = _options.Value.RawEventRetentionDays;
        if (retentionDays <= 0)
        {
            // Политика не настроена: журнал храним бессрочно — это осознанный дефолт, а не забытая ветка.
            return;
        }

        try
        {
            var cutoffUtc = DateTimeOffset.UtcNow.AddDays(-retentionDays);
            var deleted = await _repository.DeleteRawEventsOlderThanAsync(cutoffUtc, cancellationToken);
            if (deleted > 0)
            {
                _logger.LogInformation(
                    "Raw event retention removed {DeletedCount} events older than {CutoffUtc:o} ({RetentionDays} days).",
                    deleted,
                    cutoffUtc,
                    retentionDays);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Raw event retention sweep failed; continuing without it.");
        }
    }
}

using System.Data.SQLite;
using System.Threading.Channels;

namespace BadgeFed.Services;

public sealed record AnalyticsEvent(
    string DbPath,
    string EventType,
    string? ActorUri,
    string? ObjectUri,
    string? TargetUri,
    string? RemoteHost,
    string? RequestIp,
    string? UserAgent,
    string? GroupId,
    DateTime CreatedAt);

public sealed class AnalyticsEventWriter : BackgroundService
{
    private const int BatchSize = 100;
    private static readonly TimeSpan BatchWindow = TimeSpan.FromMilliseconds(250);
    private readonly Channel<AnalyticsEvent> _events;
    private readonly ILogger<AnalyticsEventWriter> _logger;
    private long _droppedEvents;

    public AnalyticsEventWriter(ILogger<AnalyticsEventWriter> logger)
    {
        _logger = logger;
        _events = Channel.CreateBounded<AnalyticsEvent>(new BoundedChannelOptions(10_000)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    }

    public bool TryEnqueue(AnalyticsEvent analyticsEvent)
    {
        var accepted = _events.Writer.TryWrite(analyticsEvent);
        if (!accepted)
        {
            var droppedEvents = Interlocked.Increment(ref _droppedEvents);
            if (droppedEvents == 1 || droppedEvents % 1_000 == 0)
            {
                _logger.LogWarning("Analytics queue is full; {DroppedEvents} events have been dropped", droppedEvents);
            }
        }

        return accepted;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batch = new List<AnalyticsEvent>(BatchSize);

        try
        {
            while (await _events.Reader.WaitToReadAsync(stoppingToken))
            {
                batch.Clear();
                if (_events.Reader.TryRead(out var firstEvent))
                {
                    batch.Add(firstEvent);
                }

                using var batchCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                batchCancellation.CancelAfter(BatchWindow);

                try
                {
                    while (batch.Count < BatchSize && await _events.Reader.WaitToReadAsync(batchCancellation.Token))
                    {
                        while (batch.Count < BatchSize && _events.Reader.TryRead(out var analyticsEvent))
                        {
                            batch.Add(analyticsEvent);
                        }
                    }
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                }

                WriteBatch(batch);
                batch.Clear();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            while (_events.Reader.TryRead(out var analyticsEvent))
            {
                batch.Add(analyticsEvent);
                if (batch.Count == BatchSize)
                {
                    WriteBatch(batch);
                    batch.Clear();
                }
            }

            if (batch.Count > 0)
            {
                WriteBatch(batch);
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _events.Writer.TryComplete();
        await base.StopAsync(cancellationToken);
    }

    private void WriteBatch(List<AnalyticsEvent> batch)
    {
        foreach (var databaseBatch in batch.GroupBy(analyticsEvent => analyticsEvent.DbPath, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var analyticsDb = new AnalyticsDbService(databaseBatch.Key);
                using var connection = analyticsDb.GetConnection();
                connection.Open();
                using var transaction = connection.BeginTransaction();
                using var command = CreateInsertCommand(connection, transaction);

                foreach (var analyticsEvent in databaseBatch)
                {
                    SetParameters(command, analyticsEvent);
                    command.ExecuteNonQuery();
                }

                transaction.Commit();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to write analytics batch for database {DbPath}", databaseBatch.Key);
            }
        }
    }

    private static SQLiteCommand CreateInsertCommand(SQLiteConnection connection, SQLiteTransaction transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"
            INSERT INTO FederationEvent (EventType, ActorUri, ObjectUri, TargetUri, RemoteHost, RequestIp, UserAgent, GroupId, CreatedAt)
            VALUES (@EventType, @ActorUri, @ObjectUri, @TargetUri, @RemoteHost, @RequestIp, @UserAgent, @GroupId, @CreatedAt)";
        command.Parameters.Add("@EventType", System.Data.DbType.String);
        command.Parameters.Add("@ActorUri", System.Data.DbType.String);
        command.Parameters.Add("@ObjectUri", System.Data.DbType.String);
        command.Parameters.Add("@TargetUri", System.Data.DbType.String);
        command.Parameters.Add("@RemoteHost", System.Data.DbType.String);
        command.Parameters.Add("@RequestIp", System.Data.DbType.String);
        command.Parameters.Add("@UserAgent", System.Data.DbType.String);
        command.Parameters.Add("@GroupId", System.Data.DbType.String);
        command.Parameters.Add("@CreatedAt", System.Data.DbType.String);
        command.Prepare();
        return command;
    }

    private static void SetParameters(SQLiteCommand command, AnalyticsEvent analyticsEvent)
    {
        command.Parameters["@EventType"].Value = analyticsEvent.EventType;
        command.Parameters["@ActorUri"].Value = (object?)analyticsEvent.ActorUri ?? DBNull.Value;
        command.Parameters["@ObjectUri"].Value = (object?)analyticsEvent.ObjectUri ?? DBNull.Value;
        command.Parameters["@TargetUri"].Value = (object?)analyticsEvent.TargetUri ?? DBNull.Value;
        command.Parameters["@RemoteHost"].Value = (object?)analyticsEvent.RemoteHost ?? DBNull.Value;
        command.Parameters["@RequestIp"].Value = (object?)analyticsEvent.RequestIp ?? DBNull.Value;
        command.Parameters["@UserAgent"].Value = (object?)analyticsEvent.UserAgent ?? DBNull.Value;
        command.Parameters["@GroupId"].Value = (object?)analyticsEvent.GroupId ?? DBNull.Value;
        command.Parameters["@CreatedAt"].Value = analyticsEvent.CreatedAt.ToString("o");
    }
}
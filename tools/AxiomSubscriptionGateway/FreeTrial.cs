using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace AxiomSubscriptionGateway;

/// <summary>
/// One-time free Axiom Cloud credit for a verified account. The upstream key stays on the gateway:
/// trial requests go through the same metered /v1/chat/completions path as paid ones, debiting a
/// small "trial-" allowance period. Off unless AXIOM_TRIAL_MICROS is set.
/// </summary>
internal sealed record FreeTrialOptions(
    long AllowanceMicros,
    int DurationDays = FreeTrialOptions.DefaultDurationDays,
    int MaxGrantsPerDay = FreeTrialOptions.DefaultMaxGrantsPerDay,
    long TotalBudgetMicros = 0)
{
    internal const int DefaultDurationDays = 30;
    internal const int DefaultMaxGrantsPerDay = 25;
    internal const long MaxAllowanceMicros = 5_000_000;

    public static FreeTrialOptions Disabled { get; } = new(0);

    public bool Enabled => AllowanceMicros > 0;

    public static FreeTrialOptions FromEnvironment()
        => Parse(Environment.GetEnvironmentVariable("AXIOM_TRIAL_MICROS"),
            Environment.GetEnvironmentVariable("AXIOM_TRIAL_DAYS"),
            Environment.GetEnvironmentVariable("AXIOM_TRIAL_MAX_PER_DAY"),
            Environment.GetEnvironmentVariable("AXIOM_TRIAL_TOTAL_BUDGET_MICROS"));

    internal static FreeTrialOptions Parse(string? micros, string? days, string? perDay, string? totalBudget)
    {
        if (!long.TryParse(micros, NumberStyles.None, CultureInfo.InvariantCulture, out long allowance) || allowance <= 0)
            return Disabled;
        if (allowance > MaxAllowanceMicros)
            throw new InvalidOperationException("AXIOM_TRIAL_MICROS is capped at 5,000,000 ($5).");

        int duration = int.TryParse(days, NumberStyles.None, CultureInfo.InvariantCulture, out int d) && d is > 0 and <= 365
            ? d : DefaultDurationDays;
        int maxPerDay = int.TryParse(perDay, NumberStyles.None, CultureInfo.InvariantCulture, out int p) && p > 0
            ? p : DefaultMaxGrantsPerDay;
        long budget = long.TryParse(totalBudget, NumberStyles.None, CultureInfo.InvariantCulture, out long b) && b > 0
            ? b : 0;
        return new FreeTrialOptions(allowance, duration, maxPerDay, budget);
    }
}

internal enum TrialClaimStatus
{
    Granted,
    Disabled,
    InvalidDevice,
    AlreadyClaimed,
    EmailAlreadyClaimed,
    DeviceAlreadyClaimed,
    NotNeeded,
    DailyLimitReached,
    BudgetExhausted
}

internal sealed record TrialClaimResult(TrialClaimStatus Status, long AllowanceMicros = 0, DateTimeOffset? EndsAt = null);

internal sealed record TrialState(bool Offered, bool Eligible, bool Claimed, bool Active, long AllowanceMicros,
    DateTimeOffset? EndsAt);

internal sealed class FreeTrialStore
{
    private readonly string _connectionString;
    private readonly FreeTrialOptions _options;
    private readonly TimeProvider _clock;

    public FreeTrialStore(string databasePath, FreeTrialOptions options, TimeProvider? clock = null)
    {
        _options = options;
        _clock = clock ?? TimeProvider.System;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, ForeignKeys = true, Pooling = false
        }.ToString();

        using var connection = Open();
        using var command = connection.CreateCommand();
        // Only one-way hashes are stored: never the raw device value or a second copy of the email.
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS trial_claim (
                account TEXT PRIMARY KEY,
                email_key TEXT NOT NULL UNIQUE,
                device_key TEXT NOT NULL UNIQUE,
                period_id TEXT NOT NULL,
                allowance INTEGER NOT NULL CHECK (allowance > 0),
                claimed_at INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS trial_claim_time ON trial_claim (claimed_at);
            """;
        command.ExecuteNonQuery();
    }

    public FreeTrialOptions Options => _options;

    /// <summary>
    /// The desktop sends a 64-hex device key (a salted SHA-256 of the Windows machine id).
    /// </summary>
    internal static bool IsValidDeviceKey(string? value)
        => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    /// <summary>
    /// Folds the usual free alias tricks into one key: case, "+tag" suffixes and Gmail dots.
    /// </summary>
    internal static string? CanonicalEmail(string? email)
    {
        string? normalized = AxiomAccountStore.NormalizeEmail(email);
        if (normalized is null || !MailAddress.TryCreate(normalized, out var address))
            return null;
        string local = address.User;
        string host = address.Host.ToLowerInvariant();
        int plus = local.IndexOf('+');
        if (plus > 0)
            local = local[..plus];
        if (host is "googlemail.com")
            host = "gmail.com";
        if (host is "gmail.com")
            local = local.Replace(".", string.Empty, StringComparison.Ordinal);
        return local.Length == 0 ? null : $"{local}@{host}";
    }

    private static string Key(string purpose, string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"axiom-trial:{purpose}:{value}"))).ToLowerInvariant();

    public TrialState GetState(AxiomAccount account, AllowanceLedger ledger)
    {
        long now = _clock.GetUtcNow().ToUnixTimeSeconds();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.allowance, p.ends, p.starts FROM trial_claim c
            LEFT JOIN allowance_period p ON p.id = c.period_id
            WHERE c.account = $account;
            """;
        command.Parameters.AddWithValue("$account", account.Id);
        using var reader = command.ExecuteReader();
        if (reader.Read())
        {
            long allowance = reader.GetInt64(0);
            long? ends = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            long? starts = reader.IsDBNull(2) ? null : reader.GetInt64(2);
            bool active = ends is long e && starts is long s && s <= now && now < e;
            return new TrialState(_options.Enabled, false, true, active, allowance,
                ends is long end ? DateTimeOffset.FromUnixTimeSeconds(end) : null);
        }

        bool eligible = _options.Enabled && !ledger.HasPaidPeriod();
        return new TrialState(_options.Enabled, eligible, false, false, _options.AllowanceMicros, null);
    }

    public TrialClaimResult Claim(AxiomAccount account, string? deviceKey, AllowanceLedger ledger)
    {
        if (!_options.Enabled)
            return new TrialClaimResult(TrialClaimStatus.Disabled);
        if (!IsValidDeviceKey(deviceKey))
            return new TrialClaimResult(TrialClaimStatus.InvalidDevice);
        string? canonical = CanonicalEmail(account.Email);
        if (canonical is null)
            return new TrialClaimResult(TrialClaimStatus.InvalidDevice);

        string emailKey = Key("email", canonical);
        string deviceHash = Key("device", deviceKey!.ToLowerInvariant());
        long now = _clock.GetUtcNow().ToUnixTimeSeconds();
        long ends = now + (_options.DurationDays * 86_400L);
        string periodId = AllowanceLedger.TrialPeriodPrefix + account.Id;

        using var connection = Open();
        // BeginTransaction is BEGIN IMMEDIATE: the cap counts and the insert are serialized.
        using var transaction = connection.BeginTransaction();

        if (Scalar(connection, transaction, "SELECT COUNT(*) FROM trial_claim WHERE account = $v", account.Id) > 0)
            return new TrialClaimResult(TrialClaimStatus.AlreadyClaimed);
        if (Scalar(connection, transaction,
                "SELECT COUNT(*) FROM allowance_period WHERE account = $v AND id NOT LIKE 'trial-%'", account.Id) > 0)
            return new TrialClaimResult(TrialClaimStatus.NotNeeded);
        if (Scalar(connection, transaction, "SELECT COUNT(*) FROM trial_claim WHERE email_key = $v", emailKey) > 0)
            return new TrialClaimResult(TrialClaimStatus.EmailAlreadyClaimed);
        if (Scalar(connection, transaction, "SELECT COUNT(*) FROM trial_claim WHERE device_key = $v", deviceHash) > 0)
            return new TrialClaimResult(TrialClaimStatus.DeviceAlreadyClaimed);
        if (Scalar(connection, transaction, "SELECT COUNT(*) FROM trial_claim WHERE claimed_at > $v", now - 86_400)
            >= _options.MaxGrantsPerDay)
            return new TrialClaimResult(TrialClaimStatus.DailyLimitReached);
        if (_options.TotalBudgetMicros > 0
            && Scalar(connection, transaction, "SELECT COALESCE(SUM(allowance), 0) FROM trial_claim WHERE claimed_at >= $v", 0L)
                + _options.AllowanceMicros > _options.TotalBudgetMicros)
            return new TrialClaimResult(TrialClaimStatus.BudgetExhausted);

        if (!ledger.TryGrantPeriod(connection, transaction, periodId, now, ends, _options.AllowanceMicros))
            return new TrialClaimResult(TrialClaimStatus.NotNeeded);

        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO trial_claim (account, email_key, device_key, period_id, allowance, claimed_at)
                VALUES ($account, $email, $device, $period, $allowance, $now);
                """;
            insert.Parameters.AddWithValue("$account", account.Id);
            insert.Parameters.AddWithValue("$email", emailKey);
            insert.Parameters.AddWithValue("$device", deviceHash);
            insert.Parameters.AddWithValue("$period", periodId);
            insert.Parameters.AddWithValue("$allowance", _options.AllowanceMicros);
            insert.Parameters.AddWithValue("$now", now);
            insert.ExecuteNonQuery();
        }

        transaction.Commit();
        return new TrialClaimResult(TrialClaimStatus.Granted, _options.AllowanceMicros, DateTimeOffset.FromUnixTimeSeconds(ends));
    }

    public (int Claims, long GrantedMicros) Totals()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*), COALESCE(SUM(allowance), 0) FROM trial_claim;";
        using var reader = command.ExecuteReader();
        reader.Read();
        return (reader.GetInt32(0), reader.GetInt64(1));
    }

    private static long Scalar(SqliteConnection connection, SqliteTransaction transaction, string sql, object value)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$v", value);
        return Convert.ToInt64(command.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}

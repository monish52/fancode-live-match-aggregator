using System.Text;

namespace Aggregator.Domain;

/// <summary>Field rules shared by every provider adapter, so push and poll validate the same way.</summary>
public static class PayloadRules
{
    // Column sizes from schema.sql. A longer value would fail in MySQL, which the webhook would report
    // as a 500 that the provider retries forever, so it is rejected here as a client error instead.
    public const int MaxIdLength = 128;       // VARCHAR(128): delivery_id, provider_match_id, ball_id
    public const int MaxOversLength = 16;     // VARCHAR(16)
    public const int MaxTextBytes = 65_535;   // TEXT holds 65,535 bytes, not characters

    public static void MaxLength(List<string> errors, string field, string? value, int max)
    {
        if (value is not null && value.Length > max) errors.Add($"{field} must be at most {max} characters");
    }

    public static void Snapshot(List<string> errors, string prefix,
        long? sequence, int? revision, string? status, int? innings, int? runs, int? wickets, string? overs)
    {
        if (sequence is null) errors.Add($"{prefix}.sequence is required");
        if (revision is null or < 1) errors.Add($"{prefix}.revision must be >= 1");
        if (status is null || !MatchStatuses.All.Contains(status)) errors.Add($"{prefix}.status is invalid");
        if (innings is null or < 1) errors.Add($"{prefix}.innings must be >= 1");
        if (runs is null or < 0) errors.Add($"{prefix}.runs must be >= 0");
        if (wickets is null or < 0) errors.Add($"{prefix}.wickets must be >= 0");
        if (overs is null) errors.Add($"{prefix}.overs is required");
        MaxLength(errors, $"{prefix}.overs", overs, MaxOversLength);
    }

    public static void Ball(List<string> errors, string prefix,
        string? ballId, long? sequence, int? revision, int? innings, int? over, int? ball, string? text)
    {
        if (string.IsNullOrWhiteSpace(ballId)) errors.Add($"{prefix}.ballId is required");
        if (sequence is null) errors.Add($"{prefix}.sequence is required");
        if (revision is null or < 1) errors.Add($"{prefix}.revision must be >= 1");
        if (innings is null or < 1) errors.Add($"{prefix}.innings must be >= 1");
        if (over is null) errors.Add($"{prefix}.over is required");
        if (ball is null) errors.Add($"{prefix}.ball is required");
        if (text is null) errors.Add($"{prefix}.text is required");
        MaxLength(errors, $"{prefix}.ballId", ballId, MaxIdLength);
        if (text is not null && Encoding.UTF8.GetByteCount(text) > MaxTextBytes)
            errors.Add($"{prefix}.text must be at most {MaxTextBytes} bytes");
    }
}

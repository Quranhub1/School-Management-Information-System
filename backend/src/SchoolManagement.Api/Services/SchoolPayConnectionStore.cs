using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace SchoolManagement.Api.Services;

public sealed record SchoolPayRuntimeCredentials(string SchoolCode, string ApiPassword, string BaseUrl, bool Enabled);

public sealed record SchoolPayConnectionStatus(
    bool Configured,
    string Status,
    string? SchoolCode,
    string? BaseUrl,
    DateTimeOffset? LastTestedAt,
    DateTimeOffset? LastSyncAt,
    string? LastError);

public sealed class SchoolPayConnectionStore
{
    private readonly IDataProtector _protector;
    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public SchoolPayConnectionStore(IDataProtectionProvider provider)
    {
        _protector = provider.CreateProtector("KSHS.SMIS.SchoolPay.ApiPassword.v1");
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var root = string.IsNullOrWhiteSpace(localData) ? AppContext.BaseDirectory : localData;
        var directory = Path.Combine(root, "SMIS", "SchoolPay");
        Directory.CreateDirectory(directory);
        _filePath = Path.Combine(directory, "connection.json");
    }

    public async Task<SchoolPayConnectionStatus> GetStatusAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var record = await ReadAsync(ct);
            return record is null
                ? new(false, "Not configured", null, null, null, null, null)
                : new(true, record.Status, record.SchoolCode, record.BaseUrl, record.LastTestedAt, record.LastSyncAt, record.LastError);
        }
        finally { _gate.Release(); }
    }

    public async Task<SchoolPayRuntimeCredentials?> GetCredentialsAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var record = await ReadAsync(ct);
            if (record is null || string.IsNullOrWhiteSpace(record.ProtectedApiPassword)) return null;
            try
            {
                return new(record.SchoolCode, _protector.Unprotect(record.ProtectedApiPassword), record.BaseUrl,
                    string.Equals(record.Status, "Connected", StringComparison.OrdinalIgnoreCase));
            }
            catch (CryptographicException) { return null; }
        }
        finally { _gate.Release(); }
    }

    public async Task SavePendingAsync(string schoolCode, string apiPassword, string baseUrl, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var previous = await ReadAsync(ct);
            var record = new StoredConnection
            {
                SchoolCode = schoolCode,
                ProtectedApiPassword = _protector.Protect(apiPassword),
                BaseUrl = baseUrl,
                Status = "Connecting",
                LastTestedAt = previous?.LastTestedAt,
                LastSyncAt = previous?.LastSyncAt
            };
            await WriteAsync(record, ct);
        }
        finally { _gate.Release(); }
    }

    public async Task SetTestResultAsync(bool connected, string? error, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var record = await ReadAsync(ct) ?? throw new InvalidOperationException("SchoolPay credentials have not been saved.");
            record.Status = connected ? "Connected" : "Connection failed";
            record.LastTestedAt = DateTimeOffset.UtcNow;
            record.LastError = connected ? null : error;
            await WriteAsync(record, ct);
        }
        finally { _gate.Release(); }
    }

    public async Task SetLastSyncAsync(DateTimeOffset at, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var record = await ReadAsync(ct);
            if (record is null) return;
            record.LastSyncAt = at;
            await WriteAsync(record, ct);
        }
        finally { _gate.Release(); }
    }

    private async Task<StoredConnection?> ReadAsync(CancellationToken ct)
    {
        if (!File.Exists(_filePath)) return null;
        await using var stream = File.OpenRead(_filePath);
        return await JsonSerializer.DeserializeAsync<StoredConnection>(stream, JsonOptions, ct);
    }

    private async Task WriteAsync(StoredConnection record, CancellationToken ct)
    {
        var temporary = _filePath + ".tmp";
        await using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
        {
            await JsonSerializer.SerializeAsync(stream, record, JsonOptions, ct);
            await stream.FlushAsync(ct);
        }
        File.Move(temporary, _filePath, overwrite: true);
    }

    private sealed class StoredConnection
    {
        public string SchoolCode { get; set; } = string.Empty;
        public string ProtectedApiPassword { get; set; } = string.Empty;
        public string BaseUrl { get; set; } = string.Empty;
        public string Status { get; set; } = "Not configured";
        public DateTimeOffset? LastTestedAt { get; set; }
        public DateTimeOffset? LastSyncAt { get; set; }
        public string? LastError { get; set; }
    }
}

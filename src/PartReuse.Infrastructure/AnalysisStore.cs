using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using System.IO.Compression;
using Microsoft.Data.Sqlite;
using PartReuse.Core;

namespace PartReuse.Infrastructure;

public sealed class AnalysisStore(string databasePath) : IAnalysisStore
{
    private const string CompressedReportPrefix = "gzip-v1:";
    private const int MaximumStoredReports = 20;
    private const long MaximumStoredReportJsonBytes = 512L * 1024 * 1024;
    private const long DatabaseVacuumThresholdBytes = 512L * 1024 * 1024;
    private const long MinimumDeletedBytesBeforeVacuum = 32L * 1024 * 1024;
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);
    private string ConnectionString => new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString();

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS variants (
                product_id TEXT NOT NULL,
                source_hash TEXT NOT NULL,
                configuration_name TEXT NOT NULL,
                json TEXT NOT NULL,
                evidence_fingerprint TEXT,
                updated_utc TEXT NOT NULL,
                PRIMARY KEY(product_id, source_hash, configuration_name)
            );
            CREATE TABLE IF NOT EXISTS reports (
                job_id TEXT PRIMARY KEY,
                created_utc TEXT NOT NULL,
                algorithm_version TEXT NOT NULL,
                model_name TEXT,
                product_names_json TEXT,
                product_count INTEGER,
                variant_count INTEGER,
                candidate_count INTEGER,
                shared_part_count INTEGER,
                json TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS issues (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                job_id TEXT,
                severity TEXT NOT NULL,
                code TEXT NOT NULL,
                message TEXT NOT NULL,
                source_path TEXT
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await EnsureVariantFingerprintColumnAsync(connection, cancellationToken);
        await EnsureReportSummaryColumnsAsync(connection, cancellationToken);
    }

    private static async Task EnsureReportSummaryColumnsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var info = connection.CreateCommand();
        info.CommandText = "PRAGMA table_info(reports);";
        await using (var reader = await info.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken)) columns.Add(reader.GetString(1));
        }
        var definitions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["product_names_json"] = "TEXT",
            ["product_count"] = "INTEGER",
            ["variant_count"] = "INTEGER",
            ["candidate_count"] = "INTEGER",
            ["shared_part_count"] = "INTEGER"
        };
        foreach (var (name, type) in definitions)
        {
            if (columns.Contains(name)) continue;
            var alter = connection.CreateCommand();
            alter.CommandText = $"ALTER TABLE reports ADD COLUMN {name} {type};";
            await alter.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task EnsureVariantFingerprintColumnAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var info = connection.CreateCommand();
        info.CommandText = "PRAGMA table_info(variants);";
        await using (var reader = await info.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken)) columns.Add(reader.GetString(1));
        }
        if (columns.Contains("evidence_fingerprint")) return;
        var alter = connection.CreateCommand();
        alter.CommandText = "ALTER TABLE variants ADD COLUMN evidence_fingerprint TEXT;";
        await alter.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<Dictionary<string, ExistingStoredVariant>> LoadExistingVariantFingerprintsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<PartVariant> variants,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, ExistingStoredVariant>(StringComparer.OrdinalIgnoreCase);
        var productIds = variants.Select(x => x.ProductId).Distinct().ToArray();
        if (productIds.Length == 0) return result;
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        var names = productIds.Select((id, index) =>
        {
            var name = $"$product{index}";
            command.Parameters.AddWithValue(name, id.ToString("N"));
            return name;
        }).ToArray();
        command.CommandText = $"""
            SELECT product_id, source_hash, configuration_name, evidence_fingerprint, json
            FROM variants
            WHERE product_id IN ({string.Join(",", names)});
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = VariantStorageKey(reader.GetString(0), reader.GetString(1), reader.GetString(2));
            result[key] = new ExistingStoredVariant(
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(3) ? reader.GetString(4) : null);
        }
        return result;
    }

    private static async Task UpdateVariantFingerprintAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        PartVariant variant,
        string fingerprint,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE variants SET evidence_fingerprint=$fingerprint
            WHERE product_id=$product AND source_hash=$hash AND configuration_name=$config;
            """;
        command.Parameters.AddWithValue("$fingerprint", fingerprint);
        command.Parameters.AddWithValue("$product", variant.ProductId.ToString("N"));
        command.Parameters.AddWithValue("$hash", variant.SourceHash);
        command.Parameters.AddWithValue("$config", variant.ConfigurationName);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SaveExtractionAsync(ExtractionResult result, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var existing = await LoadExistingVariantFingerprintsAsync(connection, transaction, result.Variants, cancellationToken);
        foreach (var variant in result.Variants)
        {
            var storageKey = VariantStorageKey(variant);
            var fingerprint = VariantEvidenceFingerprint(variant);
            if (existing.TryGetValue(storageKey, out var stored))
            {
                var storedFingerprint = stored.Fingerprint ?? TryReadVariantEvidenceFingerprint(stored.Json);
                if (string.Equals(storedFingerprint, fingerprint, StringComparison.Ordinal))
                {
                    if (stored.Fingerprint is null)
                        await UpdateVariantFingerprintAsync(connection, transaction, variant, fingerprint, cancellationToken);
                    continue;
                }
            }
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO variants(product_id, source_hash, configuration_name, json, evidence_fingerprint, updated_utc)
                VALUES($product, $hash, $config, $json, $fingerprint, $updated)
                ON CONFLICT(product_id, source_hash, configuration_name)
                DO UPDATE SET json=$json, evidence_fingerprint=$fingerprint, updated_utc=$updated;
                """;
            command.Parameters.AddWithValue("$product", variant.ProductId.ToString("N"));
            command.Parameters.AddWithValue("$hash", variant.SourceHash);
            command.Parameters.AddWithValue("$config", variant.ConfigurationName);
            command.Parameters.AddWithValue("$json", SerializeStoredVariant(variant));
            command.Parameters.AddWithValue("$fingerprint", fingerprint);
            command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task SaveReportAsync(AnalysisReport report, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR REPLACE INTO reports(
                job_id, created_utc, algorithm_version, model_name,
                product_names_json, product_count, variant_count, candidate_count,
                shared_part_count, json)
            VALUES(
                $id, $created, $algorithm, $model,
                $productNames, $productCount, $variantCount, $candidateCount,
                $sharedCount, $json);
            """;
        command.Parameters.AddWithValue("$id", report.JobId.ToString("N"));
        command.Parameters.AddWithValue("$created", report.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("$algorithm", report.Options.AlgorithmVersion);
        command.Parameters.AddWithValue("$model", report.Narrative.Source);
        command.Parameters.AddWithValue(
            "$productNames",
            JsonSerializer.Serialize(report.Products.Select(x => x.Name).ToArray(), _json));
        command.Parameters.AddWithValue("$productCount", report.Products.Count);
        command.Parameters.AddWithValue("$variantCount", report.Variants.Count);
        command.Parameters.AddWithValue("$candidateCount", report.Matches.Count);
        command.Parameters.AddWithValue("$sharedCount", report.SharedMatches.Count);
        var reportJson = JsonSerializer.Serialize(ToStoredReport(report), _json);
        command.Parameters.AddWithValue("$json", CompressReportJson(reportJson));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await TryMaintainStorageAsync(connection, cancellationToken);
    }

    private async Task TryMaintainStorageAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        try
        {
            var entries = new List<(string JobId, long JsonBytes)>();
            var select = connection.CreateCommand();
            select.CommandText = "SELECT job_id, length(json) FROM reports ORDER BY created_utc DESC;";
            await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                    entries.Add((reader.GetString(0), reader.IsDBNull(1) ? 0L : reader.GetInt64(1)));
            }

            var keptCount = 0;
            long keptBytes = 0;
            var deleted = new List<(string JobId, long JsonBytes)>();
            foreach (var entry in entries)
            {
                var keepNewest = keptCount == 0;
                var withinLimits = keptCount < MaximumStoredReports &&
                                   keptBytes + entry.JsonBytes <= MaximumStoredReportJsonBytes;
                if (keepNewest || withinLimits)
                {
                    keptCount++;
                    keptBytes += entry.JsonBytes;
                }
                else
                {
                    deleted.Add(entry);
                }
            }

            if (deleted.Count == 0) return;
            await using (var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken))
            {
                var delete = connection.CreateCommand();
                delete.Transaction = transaction;
                var parameters = deleted.Select((entry, index) =>
                {
                    var name = $"$job{index}";
                    delete.Parameters.AddWithValue(name, entry.JobId);
                    return name;
                }).ToArray();
                var list = string.Join(",", parameters);
                delete.CommandText = $"DELETE FROM issues WHERE job_id IN ({list}); DELETE FROM reports WHERE job_id IN ({list});";
                await delete.ExecuteNonQueryAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            var deletedBytes = deleted.Sum(x => x.JsonBytes);
            var physicalBytes = File.Exists(databasePath) ? new FileInfo(databasePath).Length : 0L;
            if (physicalBytes < DatabaseVacuumThresholdBytes || deletedBytes < MinimumDeletedBytesBeforeVacuum)
                return;

            var checkpoint = connection.CreateCommand();
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await checkpoint.ExecuteNonQueryAsync(cancellationToken);
            var vacuum = connection.CreateCommand();
            vacuum.CommandText = "VACUUM;";
            await vacuum.ExecuteNonQueryAsync(cancellationToken);
            var finalCheckpoint = connection.CreateCommand();
            finalCheckpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await finalCheckpoint.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            // Storage maintenance must never prevent loading or saving the current engineering report.
        }
    }

    public async Task<AnalysisReport?> TryGetLatestReportAsync(
        bool includePointCloud = true,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT json FROM reports
            ORDER BY created_utc DESC
            LIMIT 1;
            """;
        var storedJson = await command.ExecuteScalarAsync(cancellationToken) as string;
        if (string.IsNullOrWhiteSpace(storedJson)) return null;
        var json = DecompressReportJson(storedJson);
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("schema", out var schema) ||
            !string.Equals(schema.GetString(), StoredReportSchema, StringComparison.Ordinal))
            return JsonSerializer.Deserialize<AnalysisReport>(json, _json);
        var stored = JsonSerializer.Deserialize<StoredAnalysisReport>(json, _json);
        return stored is null
            ? null
            : await RestoreReportAsync(connection, stored, includePointCloud, cancellationToken);
    }

    public async Task<IReadOnlyList<AnalysisHistorySummary>> ListReportsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT job_id, created_utc, algorithm_version,
                   product_names_json, product_count, variant_count,
                   candidate_count, shared_part_count, json
            FROM reports
            ORDER BY created_utc DESC;
            """;
        var result = new List<AnalysisHistorySummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var jobId = Guid.ParseExact(reader.GetString(0), "N");
                var createdAt = DateTimeOffset.Parse(reader.GetString(1));
                var algorithm = reader.GetString(2);
                IReadOnlyList<string> products;
                int productCount;
                int variantCount;
                int candidateCount;
                int sharedPartCount;
                if (!reader.IsDBNull(3))
                {
                    products = JsonSerializer.Deserialize<string[]>(reader.GetString(3), _json) ?? [];
                    productCount = reader.IsDBNull(4) ? products.Count : reader.GetInt32(4);
                    variantCount = reader.IsDBNull(5) ? 0 : reader.GetInt32(5);
                    candidateCount = reader.IsDBNull(6) ? 0 : reader.GetInt32(6);
                    sharedPartCount = reader.IsDBNull(7) ? 0 : reader.GetInt32(7);
                }
                else
                {
                    var json = DecompressReportJson(reader.GetString(8));
                    using var document = JsonDocument.Parse(json);
                    var root = document.RootElement;
                    products = ReadProductNames(root);
                    productCount = products.Count;
                    variantCount = CountArray(root, "variants");
                    candidateCount = CountArray(root, "matches");
                    sharedPartCount = CountArray(root, "sharedMatches");
                }
                result.Add(new AnalysisHistorySummary(
                    jobId,
                    createdAt,
                    products,
                    productCount,
                    variantCount,
                    candidateCount,
                    sharedPartCount,
                    algorithm));
            }
            catch (Exception ex) when (
                ex is JsonException or InvalidDataException or FormatException)
            {
                // Skip a damaged history row without preventing access to valid projects.
            }
        }
        return result;
    }

    public async Task<AnalysisReport?> TryGetReportAsync(
        Guid jobId,
        bool includePointCloud = true,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT json FROM reports WHERE job_id=$id LIMIT 1;";
        command.Parameters.AddWithValue("$id", jobId.ToString("N"));
        var storedJson = await command.ExecuteScalarAsync(cancellationToken) as string;
        if (string.IsNullOrWhiteSpace(storedJson)) return null;
        var json = DecompressReportJson(storedJson);
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("schema", out var schema) ||
            !string.Equals(schema.GetString(), StoredReportSchema, StringComparison.Ordinal))
            return JsonSerializer.Deserialize<AnalysisReport>(json, _json);
        var stored = JsonSerializer.Deserialize<StoredAnalysisReport>(json, _json);
        return stored is null
            ? null
            : await RestoreReportAsync(connection, stored, includePointCloud, cancellationToken);
    }

    public async Task<bool> DeleteReportAsync(
        Guid jobId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var deleteIssues = connection.CreateCommand();
        deleteIssues.Transaction = transaction;
        deleteIssues.CommandText = "DELETE FROM issues WHERE job_id=$id;";
        deleteIssues.Parameters.AddWithValue("$id", jobId.ToString("N"));
        await deleteIssues.ExecuteNonQueryAsync(cancellationToken);
        var deleteReport = connection.CreateCommand();
        deleteReport.Transaction = transaction;
        deleteReport.CommandText = "DELETE FROM reports WHERE job_id=$id;";
        deleteReport.Parameters.AddWithValue("$id", jobId.ToString("N"));
        var deleted = await deleteReport.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return deleted > 0;
    }

    private static int CountArray(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.Array
            ? value.GetArrayLength()
            : 0;

    private static IReadOnlyList<string> ReadProductNames(JsonElement root)
    {
        if (!root.TryGetProperty("products", out var products) ||
            products.ValueKind != JsonValueKind.Array)
            return [];
        return products.EnumerateArray()
            .Select(product =>
                product.TryGetProperty("name", out var name) ? name.GetString() : null)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Cast<string>()
            .ToArray();
    }

    public async Task<PartVariant?> TryGetCachedVariantAsync(
        Guid productId, string sourceHash, string configurationName, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT json FROM variants
            WHERE product_id=$product AND source_hash=$hash AND configuration_name=$config;
            """;
        command.Parameters.AddWithValue("$product", productId.ToString("N"));
        command.Parameters.AddWithValue("$hash", sourceHash);
        command.Parameters.AddWithValue("$config", configurationName);
        var json = await command.ExecuteScalarAsync(cancellationToken) as string;
        return json is null ? null : DeserializeStoredVariant(json);
    }

    public async Task<StoredProductDataClearResult> ClearProductDataAsync(
        IReadOnlyCollection<Guid> productIds,
        CancellationToken cancellationToken = default)
    {
        var ids = productIds.ToHashSet();
        if (ids.Count == 0) return new StoredProductDataClearResult(0, 0);

        await InitializeAsync(cancellationToken);
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        var reportIds = new List<string>();
        var selectReports = connection.CreateCommand();
        selectReports.Transaction = transaction;
        selectReports.CommandText = "SELECT job_id, json FROM reports;";
        await using (var reader = await selectReports.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var jobId = reader.GetString(0);
                var stored = reader.GetString(1);
                if (ReportContainsAnyProduct(stored, ids)) reportIds.Add(jobId);
            }
        }

        var deleteVariants = connection.CreateCommand();
        deleteVariants.Transaction = transaction;
        var productParameters = ids.Select((id, index) =>
        {
            var name = $"$product{index}";
            deleteVariants.Parameters.AddWithValue(name, id.ToString("N"));
            return name;
        }).ToArray();
        deleteVariants.CommandText = $"DELETE FROM variants WHERE product_id IN ({string.Join(",", productParameters)});";
        var deletedVariants = await deleteVariants.ExecuteNonQueryAsync(cancellationToken);

        if (reportIds.Count > 0)
        {
            var deleteReports = connection.CreateCommand();
            deleteReports.Transaction = transaction;
            var reportParameters = reportIds.Select((id, index) =>
            {
                var name = $"$job{index}";
                deleteReports.Parameters.AddWithValue(name, id);
                return name;
            }).ToArray();
            var list = string.Join(",", reportParameters);
            deleteReports.CommandText = $"DELETE FROM issues WHERE job_id IN ({list}); DELETE FROM reports WHERE job_id IN ({list});";
            await deleteReports.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new StoredProductDataClearResult(deletedVariants, reportIds.Count);
    }

    private static bool ReportContainsAnyProduct(string storedJson, IReadOnlySet<Guid> productIds)
    {
        try
        {
            var json = DecompressReportJson(storedJson);
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("products", out var products) ||
                products.ValueKind != JsonValueKind.Array)
                return false;
            foreach (var product in products.EnumerateArray())
            {
                if (!product.TryGetProperty("id", out var idProperty)) continue;
                if (Guid.TryParse(idProperty.GetString(), out var id) && productIds.Contains(id))
                    return true;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException)
        {
            // A corrupt historical report must not block clearing current product data.
        }
        return false;
    }

    private const string StoredVariantSchemaV2 = "part-variant.v2.compact";
    private const string StoredVariantSchema = "part-variant.v3.compact-float";
    private const string StoredReportSchema = "analysis-report.v2.normalized";

    private string SerializeStoredVariant(PartVariant variant)
    {
        var envelope = new StoredVariantEnvelope(
            StoredVariantSchema,
            StripPointCloud(variant),
            CompressPointCloud(variant.Geometry.PointCloud));
        return JsonSerializer.Serialize(envelope, _json);
    }

    private PartVariant? DeserializeStoredVariant(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("schema", out var schema))
            return JsonSerializer.Deserialize<PartVariant>(json, _json);
        var schemaName = schema.GetString();
        if (!string.Equals(schemaName, StoredVariantSchema, StringComparison.Ordinal) &&
            !string.Equals(schemaName, StoredVariantSchemaV2, StringComparison.Ordinal))
            return JsonSerializer.Deserialize<PartVariant>(json, _json);
        var envelope = JsonSerializer.Deserialize<StoredVariantEnvelope>(json, _json);
        if (envelope is null) return null;
        return envelope.Metadata with
        {
            Geometry = envelope.Metadata.Geometry with
            {
                PointCloud = DecompressPointCloud(
                    envelope.PointCloudGzipBase64,
                    string.Equals(schemaName, StoredVariantSchema, StringComparison.Ordinal))
            }
        };
    }

    private static PartVariant StripPointCloud(PartVariant variant) => variant with
    {
        Geometry = variant.Geometry with { PointCloud = [] }
    };

    private static string CompressPointCloud(IReadOnlyList<Point3D> points)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, true))
        using (var writer = new BinaryWriter(gzip))
        {
            writer.Write(points.Count);
            foreach (var point in points)
            {
                writer.Write((float)point.X);
                writer.Write((float)point.Y);
                writer.Write((float)point.Z);
            }
        }
        return Convert.ToBase64String(output.ToArray());
    }

    private static IReadOnlyList<Point3D> DecompressPointCloud(string encoded, bool singlePrecision)
    {
        if (string.IsNullOrWhiteSpace(encoded)) return [];
        using var input = new MemoryStream(Convert.FromBase64String(encoded));
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var reader = new BinaryReader(gzip);
        var count = reader.ReadInt32();
        var points = new Point3D[count];
        for (var index = 0; index < count; index++)
            points[index] = singlePrecision
                ? new Point3D(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle())
                : new Point3D(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble());
        return points;
    }

    private static string CompressReportJson(string json)
    {
        var input = Encoding.UTF8.GetBytes(json);
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, true))
            gzip.Write(input, 0, input.Length);
        return CompressedReportPrefix + Convert.ToBase64String(output.ToArray());
    }

    private static string DecompressReportJson(string stored)
    {
        if (!stored.StartsWith(CompressedReportPrefix, StringComparison.Ordinal)) return stored;
        var compressed = Convert.FromBase64String(stored[CompressedReportPrefix.Length..]);
        using var input = new MemoryStream(compressed);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private static StoredAnalysisReport ToStoredReport(AnalysisReport report) => new(
        StoredReportSchema,
        report.JobId,
        report.CreatedAt,
        report.Products,
        report.Variants.Select(StripPointCloud).ToArray(),
        report.Matches.Select(ToStoredMatch).ToArray(),
        report.UniqueParts.Select(x => x.Id).ToArray(),
        report.Issues,
        report.Options,
        report.Narrative,
        report.PerformanceSeconds,
        report.Elapsed,
        report.SharedMatches.Select(ToStoredMatch).ToArray(),
        report.MirroredMatches.Select(ToStoredMatch).ToArray());

    private static StoredSimilarityBreakdown ToStoredMatch(SimilarityBreakdown match) => new(
        match.Left.Id,
        match.Right.Id,
        match.GeometryScore,
        match.DimensionScore,
        match.ManufacturingScore,
        match.MaterialScore,
        match.DrawingScore,
        match.AssemblyContextScore,
        match.TotalScore,
        match.EvidenceCoverage,
        match.Level,
        match.IsMirrored,
        match.IsScaled,
        match.HasMaterialConflict,
        match.HasDrawingConflict,
        match.Reasons,
        match.AlgorithmVersion,
        match.PointCloudScore,
        match.InitialPointCloudScore,
        match.PointSampleLimitUsed);

    private async Task<AnalysisReport> RestoreReportAsync(
        SqliteConnection connection,
        StoredAnalysisReport stored,
        bool includePointCloud,
        CancellationToken cancellationToken)
    {
        var products = ProductVariantScope.EnsureDistinctProductNames(stored.Products);
        var productNames = products.ToDictionary(product => product.Id, product => product.Name);
        var variants = stored.Variants.Select(variant =>
            productNames.TryGetValue(variant.ProductId, out var productName)
                ? variant with { ProductName = productName }
                : variant).ToArray();
        if (includePointCloud)
        {
            var persisted = await LoadPersistedVariantsAsync(connection, products, cancellationToken);
            variants = stored.Variants.Select(metadata =>
            {
                var restored = persisted.GetValueOrDefault(VariantStorageKey(metadata)) ?? metadata;
                return productNames.TryGetValue(restored.ProductId, out var productName)
                    ? restored with { ProductName = productName }
                    : restored;
            }).ToArray();
        }
        var scoped = ProductVariantScope.KeepLocallyOwnedVariants(variants, products);
        variants = scoped.Variants.ToArray();
        var currentDefaults = new SimilarityOptions();
        // Assembly context is retained in every variant and comparison for risk
        // review, but current part-reuse scoring deliberately gives it no weight.
        // Migrating here updates historical reports instantly without rerunning ICP.
        var restoredOptions = stored.Options with
        {
            Weights = stored.Options.Weights with
            {
                Manufacturing = currentDefaults.Weights.Manufacturing,
                Material = currentDefaults.Weights.Material,
                Drawing = 0,
                AssemblyContext = 0
            },
            AlgorithmVersion = currentDefaults.AlgorithmVersion
        };
        var byId = variants.ToDictionary(x => x.Id);
        var matches = stored.Matches
            .Where(x => byId.ContainsKey(x.LeftId) && byId.ContainsKey(x.RightId))
            .Select(x => x.ToDomain(byId[x.LeftId], byId[x.RightId]))
            .Select(SimilarityEngine.RecalculatePhysicalDimensionScore)
            .Select(x => SimilarityEngine.RecalculateComposite(x, restoredOptions))
            .ToArray();
        var storedSharedMatches = stored.SharedMatches?
            .Where(x => byId.ContainsKey(x.LeftId) && byId.ContainsKey(x.RightId))
            .Select(x => x.ToDomain(byId[x.LeftId], byId[x.RightId]))
            .Select(SimilarityEngine.RecalculatePhysicalDimensionScore)
            .Select(x => SimilarityEngine.RecalculateComposite(x, restoredOptions))
            .ToArray();
        var storedMirroredMatches = stored.MirroredMatches?
            .Where(x => byId.ContainsKey(x.LeftId) && byId.ContainsKey(x.RightId))
            .Select(x => x.ToDomain(byId[x.LeftId], byId[x.RightId]))
            .Select(SimilarityEngine.RecalculatePhysicalDimensionScore)
            .Select(x => SimilarityEngine.RecalculateComposite(x, restoredOptions))
            .ToArray() ?? [];
        var partLevel = PartLevelMatchAggregator.Aggregate(
            variants,
            matches.Concat(storedMirroredMatches).ToArray(),
            storedSharedMatches,
            restoredOptions.Thresholds.ReferenceGeometry);
        partLevel = PartLevelMatchAggregator.OrientByProductOrder(
            partLevel,
            products.Select(product => product.Id).ToArray());
        return new AnalysisReport
        {
            JobId = stored.JobId,
            CreatedAt = stored.CreatedAt,
            Products = products,
            Variants = variants,
            Matches = partLevel.Matches,
            SharedMatches = partLevel.SharedMatches,
            MirroredMatches = partLevel.MirroredMatches,
            UniqueParts = partLevel.UniqueParts,
            Issues = stored.Issues.Concat(scoped.Issues).ToArray(),
            Options = restoredOptions,
            Narrative = stored.Narrative,
            PerformanceSeconds = stored.PerformanceSeconds,
            Elapsed = stored.Elapsed
        };
    }

    private async Task<Dictionary<string, PartVariant>> LoadPersistedVariantsAsync(
        SqliteConnection connection,
        IReadOnlyList<ProductFolder> products,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, PartVariant>(StringComparer.OrdinalIgnoreCase);
        if (products.Count == 0) return result;
        var command = connection.CreateCommand();
        var parameters = products.Select((product, index) =>
        {
            var name = $"$product{index}";
            command.Parameters.AddWithValue(name, product.Id.ToString("N"));
            return name;
        }).ToArray();
        command.CommandText = $"SELECT json FROM variants WHERE product_id IN ({string.Join(",", parameters)});";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var variant = DeserializeStoredVariant(reader.GetString(0));
            if (variant is not null) result[VariantStorageKey(variant)] = variant;
        }
        return result;
    }

    private static string VariantStorageKey(PartVariant variant) =>
        $"{variant.ProductId:N}|{variant.SourceHash}|{variant.ConfigurationName}";

    private static string VariantStorageKey(string productId, string sourceHash, string configurationName) =>
        $"{productId}|{sourceHash}|{configurationName}";

    private static string VariantEvidenceFingerprint(PartVariant variant) =>
        VariantEvidenceFingerprint(
            variant.SourceHash,
            variant.ConfigurationName,
            variant.AssemblyContext.OccurrenceCount,
            variant.AssemblyContext.MateCount,
            variant.AssemblyContext.ParentAssemblyCount,
            variant.AssemblyContext.MateTypeCounts);

    private static string VariantEvidenceFingerprint(
        string sourceHash,
        string configurationName,
        int occurrenceCount,
        int mateCount,
        int parentAssemblyCount,
        IReadOnlyDictionary<string, int> mateTypeCounts)
    {
        var raw = string.Join("|",
            "variant-evidence.v1",
            sourceHash,
            configurationName,
            occurrenceCount,
            mateCount,
            parentAssemblyCount,
            string.Join(",", mateTypeCounts
                .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .Select(x => $"{x.Key}={x.Value}")));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    private static string? TryReadVariantEvidenceFingerprint(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var metadata = root.TryGetProperty("metadata", out var storedMetadata)
                ? storedMetadata
                : root;
            var sourceHash = metadata.GetProperty("sourceHash").GetString() ?? "";
            var configuration = metadata.GetProperty("configurationName").GetString() ?? "";
            var context = metadata.GetProperty("assemblyContext");
            var mateTypes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (context.TryGetProperty("mateTypeCounts", out var counts) &&
                counts.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in counts.EnumerateObject())
                    mateTypes[property.Name] = property.Value.GetInt32();
            }
            return VariantEvidenceFingerprint(
                sourceHash,
                configuration,
                context.GetProperty("occurrenceCount").GetInt32(),
                context.GetProperty("mateCount").GetInt32(),
                context.GetProperty("parentAssemblyCount").GetInt32(),
                mateTypes);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }

    private sealed record StoredVariantEnvelope(
        string Schema,
        PartVariant Metadata,
        string PointCloudGzipBase64);

    private sealed record ExistingStoredVariant(string? Fingerprint, string? Json);

    private sealed record StoredAnalysisReport(
        string Schema,
        Guid JobId,
        DateTimeOffset CreatedAt,
        IReadOnlyList<ProductFolder> Products,
        IReadOnlyList<PartVariant> Variants,
        IReadOnlyList<StoredSimilarityBreakdown> Matches,
        IReadOnlyList<Guid> UniquePartIds,
        IReadOnlyList<ExtractionIssue> Issues,
        SimilarityOptions Options,
        ReportNarrative Narrative,
        IReadOnlyDictionary<string, double> PerformanceSeconds,
        TimeSpan Elapsed,
        IReadOnlyList<StoredSimilarityBreakdown>? SharedMatches = null,
        IReadOnlyList<StoredSimilarityBreakdown>? MirroredMatches = null);

    private sealed record StoredSimilarityBreakdown(
        Guid LeftId,
        Guid RightId,
        double GeometryScore,
        double DimensionScore,
        double ManufacturingScore,
        double? MaterialScore,
        double? DrawingScore,
        double? AssemblyContextScore,
        double TotalScore,
        double EvidenceCoverage,
        SimilarityLevel Level,
        bool IsMirrored,
        bool IsScaled,
        bool HasMaterialConflict,
        bool HasDrawingConflict,
        IReadOnlyList<string> Reasons,
        string AlgorithmVersion,
        double? PointCloudScore = null,
        double? InitialPointCloudScore = null,
        int PointSampleLimitUsed = 0)
    {
        public SimilarityBreakdown ToDomain(PartVariant left, PartVariant right) => new()
        {
            Left = left,
            Right = right,
            GeometryScore = GeometryScore,
            PointCloudScore = PointCloudScore,
            InitialPointCloudScore = InitialPointCloudScore,
            PointSampleLimitUsed = PointSampleLimitUsed,
            DimensionScore = DimensionScore,
            ManufacturingScore = ManufacturingScore,
            MaterialScore = MaterialScore,
            DrawingScore = DrawingScore,
            AssemblyContextScore = AssemblyContextScore,
            TotalScore = TotalScore,
            EvidenceCoverage = EvidenceCoverage,
            Level = Level,
            IsMirrored = IsMirrored,
            IsScaled = IsScaled,
            HasMaterialConflict = HasMaterialConflict,
            HasDrawingConflict = HasDrawingConflict,
            Reasons = Reasons,
            AlgorithmVersion = AlgorithmVersion
        };
    }
}

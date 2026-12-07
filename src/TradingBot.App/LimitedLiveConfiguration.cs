using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TradingBot.App;

/// <summary>Inert, evidence-referenced configuration metadata for limited-live review.</summary>
public sealed class LimitedLiveConfiguration
{
    public const int CurrentFormatVersion = 1;
    public const string LimitedLiveMode = "limited-live";

    private static readonly JsonSerializerOptions WireOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        WriteIndented = true
    };

    public int FormatVersion { get; } = CurrentFormatVersion;
    public string ConfigurationId { get; }
    public string Mode { get; }
    public IReadOnlyDictionary<string, decimal?> Parameters { get; }
    public IReadOnlyList<string> EvidenceIdentities { get; }
    public string? ApprovalIdentity { get; }
    public string? ApprovalBindingIdentity { get; }
    public string? ApprovalRecordCanonicalJson { get; }
    public string? ParameterApprovalCanonicalJson { get; }
    private readonly PromotionReviewRecord? _approvalRecord;
    private readonly LimitedLiveParameterApproval? _parameterApproval;

    public LimitedLiveConfiguration(string configurationId,
        IReadOnlyDictionary<string, decimal?> parameters,
        IReadOnlyList<string> evidenceIdentities, string? approvalIdentity,
        string? approvalBindingIdentity = null)
        : this(configurationId, parameters, evidenceIdentities, approvalIdentity,
            approvalBindingIdentity, approvalRecord: null, parameterApproval: null)
    {
    }

    private LimitedLiveConfiguration(string configurationId,
        IReadOnlyDictionary<string, decimal?> parameters,
        IReadOnlyList<string> evidenceIdentities, string? approvalIdentity,
        string? approvalBindingIdentity, PromotionReviewRecord? approvalRecord,
        LimitedLiveParameterApproval? parameterApproval)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configurationId);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(evidenceIdentities);
        if (configurationId.Length > 128 || configurationId.Any(char.IsControl))
        {
            throw new ArgumentException("Configuration identity is invalid.", nameof(configurationId));
        }

        SortedDictionary<string, decimal?> parameterCopy = new(StringComparer.Ordinal);
        foreach ((string name, decimal? value) in parameters)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name.Any(char.IsControl))
            {
                throw new ArgumentException("Parameter identity is invalid.", nameof(parameters));
            }

            parameterCopy.Add(name, value);
        }

        string[] evidenceCopy = evidenceIdentities.Select(value => RequireIdentity(value,
                nameof(evidenceIdentities)))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        ConfigurationId = configurationId;
        Mode = LimitedLiveMode;
        Parameters = parameterCopy;
        EvidenceIdentities = evidenceCopy;
        _approvalRecord = approvalRecord;
        _parameterApproval = parameterApproval;
        ApprovalIdentity = approvalRecord is null
            ? OptionalIdentity(approvalIdentity, nameof(approvalIdentity))
            : approvalRecord.DecisionIdentity;
        ApprovalBindingIdentity = approvalRecord is null
            ? OptionalIdentity(approvalBindingIdentity, nameof(approvalBindingIdentity))
            : ContentIdentity;
        ApprovalRecordCanonicalJson = approvalRecord?.CanonicalJson;
        ParameterApprovalCanonicalJson = parameterApproval?.CanonicalJson;
    }

    public static LimitedLiveConfiguration FromPromotionReview(
        string configurationId, IReadOnlyDictionary<string, decimal?> parameters,
        PromotionReviewRecord review)
    {
        ArgumentNullException.ThrowIfNull(review);
        ValidateReview(review);
        string[] evidenceIdentities = review.EvidenceReferences
            .Select(static value => value.EvidenceIdentity)
            .Order(StringComparer.Ordinal).ToArray();
        return new LimitedLiveConfiguration(configurationId, parameters, evidenceIdentities,
            review.DecisionIdentity, approvalBindingIdentity: null, review,
            parameterApproval: null);
    }

    public static LimitedLiveConfiguration FromPromotionReview(
        string configurationId, IReadOnlyDictionary<string, decimal?> parameters,
        PromotionReviewRecord review, LimitedLiveParameterApproval parameterApproval)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(parameterApproval);
        ValidateReview(review);
        string[] evidenceIdentities = review.EvidenceReferences
            .Select(static value => value.EvidenceIdentity)
            .Order(StringComparer.Ordinal).ToArray();
        LimitedLiveConfiguration configuration = new(configurationId, parameters,
            evidenceIdentities, review.DecisionIdentity, approvalBindingIdentity: null, review,
            parameterApproval);
        if (!configuration.IsParameterApprovalBound())
        {
            throw new ArgumentException(
                "The parameter approval does not bind the exact limited-live configuration.",
                nameof(parameterApproval));
        }

        return configuration;
    }

    public string ContentIdentity => Hash(JsonSerializer.Serialize(new ContentWire(
        ConfigurationId, Parameters, EvidenceIdentities), WireOptions));

    public LimitedLiveConfigurationAssessment Assess()
    {
        List<string> blockers = [];
        if (Parameters.Count == 0)
        {
            blockers.Add("parameters-missing");
        }

        foreach ((string name, decimal? value) in Parameters)
        {
            if (value is null)
            {
                blockers.Add($"parameter-unknown:{name}");
            }
        }

        if (EvidenceIdentities.Count == 0)
        {
            blockers.Add("evidence-missing");
        }

        if (ApprovalIdentity is null)
        {
            blockers.Add("approval-missing");
        }
        else if (_approvalRecord is null)
        {
            blockers.Add("approval-unverified");
            if (!StringComparer.Ordinal.Equals(ApprovalBindingIdentity, ContentIdentity))
            {
                blockers.Add("approval-binding-mismatch");
            }
        }
        else if (!IsReviewBound(_approvalRecord)
            || _parameterApproval is null
            || !IsParameterApprovalBound()
            || !StringComparer.Ordinal.Equals(ApprovalBindingIdentity, ContentIdentity))
        {
            blockers.Add("approval-invalid");
        }

        return new LimitedLiveConfigurationAssessment(blockers.Count == 0, blockers);
    }

    public string ToJson() => JsonSerializer.Serialize(new WireConfiguration(
        CurrentFormatVersion, ConfigurationId, LimitedLiveMode, Parameters,
        EvidenceIdentities, ApprovalIdentity, ApprovalBindingIdentity,
        ApprovalRecordCanonicalJson, ParameterApprovalCanonicalJson), WireOptions);

    public static LimitedLiveConfiguration Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            RejectDuplicateProperties(document.RootElement);
            WireConfiguration wire = JsonSerializer.Deserialize<WireConfiguration>(json,
                WireOptions) ?? throw new JsonException();
            if (wire.FormatVersion != CurrentFormatVersion
                || !StringComparer.Ordinal.Equals(wire.Mode, LimitedLiveMode))
            {
                throw new JsonException();
            }

            LimitedLiveConfiguration configuration;
            if (wire.ApprovalRecordCanonicalJson is null)
            {
                configuration = new LimitedLiveConfiguration(wire.ConfigurationId,
                    wire.Parameters, wire.EvidenceIdentities, wire.ApprovalIdentity,
                    wire.ApprovalBindingIdentity, approvalRecord: null,
                    parameterApproval: null);
            }
            else
            {
                PromotionReviewRecord review = PromotionReviewRecord.Deserialize(
                    wire.ApprovalRecordCanonicalJson);
                ValidateReview(review);
                if (!StringComparer.Ordinal.Equals(wire.ApprovalIdentity,
                        review.DecisionIdentity))
                {
                    throw new JsonException();
                }

                LimitedLiveParameterApproval? parameterApproval = wire.ParameterApprovalCanonicalJson
                    is null ? null : LimitedLiveParameterApproval.Parse(
                        wire.ParameterApprovalCanonicalJson);
                configuration = new LimitedLiveConfiguration(wire.ConfigurationId,
                    wire.Parameters, wire.EvidenceIdentities, review.DecisionIdentity,
                    approvalBindingIdentity: null, review, parameterApproval);
                if (!StringComparer.Ordinal.Equals(wire.ApprovalBindingIdentity,
                        configuration.ContentIdentity)
                    || !configuration.EvidenceIdentities.SequenceEqual(
                        review.EvidenceReferences.Select(static value => value.EvidenceIdentity),
                        StringComparer.Ordinal)
                    || (parameterApproval is not null
                        && !configuration.IsParameterApprovalBound()))
                {
                    throw new JsonException();
                }
            }
            if (!StringComparer.Ordinal.Equals(configuration.ToJson(), json))
            {
                throw new JsonException();
            }

            return configuration;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException
            or InvalidOperationException or NotSupportedException or OverflowException)
        {
            throw new JsonException("The limited-live configuration is invalid.");
        }
    }

    public static LimitedLiveConfiguration Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            return Parse(File.ReadAllText(path));
        }
        catch (JsonException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new IOException("The limited-live configuration could not be read.");
        }
    }

    private static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                {
                    throw new JsonException();
                }

                RejectDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                RejectDuplicateProperties(item);
            }
        }
    }

    private static string RequireIdentity(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (value.Length > 256 || value.Any(char.IsControl))
        {
            throw new ArgumentException("Evidence identity is invalid.", parameterName);
        }

        return value;
    }

    private static string? OptionalIdentity(string? value, string parameterName) =>
        value is null ? null : RequireIdentity(value, parameterName);

    private static void ValidateReview(PromotionReviewRecord review)
    {
        if (review.Verdict != PromotionReviewVerdict.AcceptedForReviewGate
            || review.Blockers.Count > 0 || review.Unknowns.Count > 0
            || review.GrantsExecutionAuthority
            || review.EvidenceReferences.Count == 0
            || review.EvidenceReferences.Any(static value =>
                value.Status != PromotionEvidenceStatus.Provided)
            || PromotionReviewCanonical.ContainsSynthetic(review.Provenance)
            || review.EvidenceReferences.Any(static value =>
                PromotionReviewCanonical.ContainsSynthetic(value.Provenance)))
        {
            throw new ArgumentException(
                "Only a resolved non-synthetic promotion review can bind a configuration.",
                nameof(review));
        }
    }

    private bool IsReviewBound(PromotionReviewRecord review) =>
        review.Verdict == PromotionReviewVerdict.AcceptedForReviewGate
        && StringComparer.Ordinal.Equals(review.DecisionIdentity, ApprovalIdentity)
        && !review.GrantsExecutionAuthority
        && EvidenceIdentities.SequenceEqual(
            review.EvidenceReferences.Select(static value => value.EvidenceIdentity),
            StringComparer.Ordinal)
        && review.Blockers.Count == 0 && review.Unknowns.Count == 0
        && review.EvidenceReferences.Count > 0
        && review.EvidenceReferences.All(static value =>
            value.Status == PromotionEvidenceStatus.Provided)
        && !PromotionReviewCanonical.ContainsSynthetic(review.Provenance)
        && !review.EvidenceReferences.Any(static value =>
            PromotionReviewCanonical.ContainsSynthetic(value.Provenance));

    private bool IsParameterApprovalBound() =>
        _approvalRecord is not null && _parameterApproval is not null
        && _parameterApproval.Matches(ContentIdentity, Parameters,
            _approvalRecord.DecisionIdentity);

    private static string Hash(string value) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed record ContentWire(string ConfigurationId,
        IReadOnlyDictionary<string, decimal?> Parameters,
        IReadOnlyList<string> EvidenceIdentities);

    private sealed record WireConfiguration(int FormatVersion, string ConfigurationId,
        string Mode, IReadOnlyDictionary<string, decimal?> Parameters,
        IReadOnlyList<string> EvidenceIdentities, string? ApprovalIdentity,
        string? ApprovalBindingIdentity, string? ApprovalRecordCanonicalJson,
        string? ParameterApprovalCanonicalJson);
}

public sealed record LimitedLiveConfigurationAssessment(bool ReadyForReview,
    IReadOnlyList<string> Blockers);

/// <summary>Explicit reviewer metadata bound to one exact limited-live configuration.</summary>
public sealed class LimitedLiveParameterApproval
{
    public const int CurrentFormatVersion = 1;

    private static readonly JsonSerializerOptions WireOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        WriteIndented = true
    };

    private LimitedLiveParameterApproval(string approvalReference,
        string promotionReviewIdentity, string configurationIdentity,
        IReadOnlyDictionary<string, decimal?> parameters, string approverReference,
        string approvedAt)
    {
        ApprovalReference = RequireLabel(approvalReference, nameof(approvalReference));
        PromotionReviewIdentity = RequireLabel(promotionReviewIdentity,
            nameof(promotionReviewIdentity));
        ConfigurationIdentity = RequireLabel(configurationIdentity,
            nameof(configurationIdentity));
        Parameters = CopyParameters(parameters);
        ApproverReference = RequireLabel(approverReference, nameof(approverReference));
        ApprovedAt = RequireTimestamp(approvedAt);
        ApprovalIdentity = Hash(JsonSerializer.Serialize(ToWire(identity: null), WireOptions));
        CanonicalJson = JsonSerializer.Serialize(ToWire(ApprovalIdentity), WireOptions);
    }

    public int FormatVersion { get; } = CurrentFormatVersion;
    public string ApprovalIdentity { get; }
    public string ApprovalReference { get; }
    public string PromotionReviewIdentity { get; }
    public string ConfigurationIdentity { get; }
    public IReadOnlyDictionary<string, decimal?> Parameters { get; }
    public string ApproverReference { get; }
    public string ApprovedAt { get; }
    public string CanonicalJson { get; }

    public static LimitedLiveParameterApproval Create(string approvalReference,
        string promotionReviewIdentity, string configurationIdentity,
        IReadOnlyDictionary<string, decimal?> parameters, string approverReference,
        string approvedAt) => new(approvalReference, promotionReviewIdentity,
            configurationIdentity, parameters, approverReference, approvedAt);

    public bool Matches(string configurationIdentity,
        IReadOnlyDictionary<string, decimal?> parameters,
        string promotionReviewIdentity)
    {
        return StringComparer.Ordinal.Equals(ConfigurationIdentity, configurationIdentity)
            && StringComparer.Ordinal.Equals(PromotionReviewIdentity, promotionReviewIdentity)
            && ParametersEqual(Parameters, parameters);
    }

    public string ToJson() => CanonicalJson;

    public static LimitedLiveParameterApproval Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            RejectDuplicateProperties(document.RootElement);
            WireApproval wire = JsonSerializer.Deserialize<WireApproval>(json, WireOptions)
                ?? throw new JsonException();
            if (wire.FormatVersion != CurrentFormatVersion)
            {
                throw new JsonException();
            }

            LimitedLiveParameterApproval approval = new(wire.ApprovalReference,
                wire.PromotionReviewIdentity, wire.ConfigurationIdentity, wire.Parameters,
                wire.ApproverReference, wire.ApprovedAt);
            if (!StringComparer.Ordinal.Equals(approval.ApprovalIdentity, wire.ApprovalIdentity)
                || !StringComparer.Ordinal.Equals(approval.CanonicalJson, json))
            {
                throw new JsonException();
            }

            return approval;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException
            or InvalidOperationException or NotSupportedException or OverflowException)
        {
            throw new JsonException("The limited-live parameter approval is invalid.");
        }
    }

    private WireApproval ToWire(string? identity) => new(CurrentFormatVersion, identity,
        ApprovalReference, PromotionReviewIdentity, ConfigurationIdentity, Parameters,
        ApproverReference, ApprovedAt);

    private static SortedDictionary<string, decimal?> CopyParameters(
        IReadOnlyDictionary<string, decimal?> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        SortedDictionary<string, decimal?> copy = new(StringComparer.Ordinal);
        foreach ((string name, decimal? value) in parameters)
        {
            if (value is null)
            {
                throw new ArgumentException(
                    "An explicit parameter approval cannot contain unknown values.",
                    nameof(parameters));
            }

            copy.Add(RequireLabel(name, nameof(parameters)), value);
        }

        if (copy.Count == 0)
        {
            throw new ArgumentException("An explicit parameter approval cannot be empty.",
                nameof(parameters));
        }

        return copy;
    }

    private static bool ParametersEqual(IReadOnlyDictionary<string, decimal?> expected,
        IReadOnlyDictionary<string, decimal?> actual)
    {
        if (expected.Count != actual.Count)
        {
            return false;
        }

        foreach ((string name, decimal? value) in expected)
        {
            if (!actual.TryGetValue(name, out decimal? actualValue)
                || actualValue != value)
            {
                return false;
            }
        }

        return true;
    }

    private static string RequireLabel(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (value.Length > 256 || value.Any(char.IsControl)
            || value.Contains('\r') || value.Contains('\n'))
        {
            throw new ArgumentException("Approval metadata is invalid.", parameterName);
        }

        return value;
    }

    private static string RequireTimestamp(string value)
    {
        RequireLabel(value, nameof(value));
        if (!DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out DateTimeOffset parsed))
        {
            throw new ArgumentException("Approval timestamp is invalid.", nameof(value));
        }

        return parsed.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string Hash(string value) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                {
                    throw new JsonException();
                }

                RejectDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                RejectDuplicateProperties(item);
            }
        }
    }

    private sealed record WireApproval(int FormatVersion, string? ApprovalIdentity,
        string ApprovalReference, string PromotionReviewIdentity, string ConfigurationIdentity,
        IReadOnlyDictionary<string, decimal?> Parameters, string ApproverReference,
        string ApprovedAt);
}

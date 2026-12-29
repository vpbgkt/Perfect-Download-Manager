using System.Text.Json.Serialization;

namespace PDM.PhoneLinks;

/// <summary>A phone that may send links to this PC.</summary>
public sealed record PairedPhone(string Id, string Name, DateTimeOffset Added, DateTimeOffset? LastLink);

/// <summary>A link that arrived from a phone.</summary>
/// <param name="Id">Its id.</param>
/// <param name="Url">The link. Always http or https.</param>
/// <param name="PhoneName">The phone it came from.</param>
/// <param name="Sent">When it was sent.</param>
/// <param name="IsNew">The user has not seen it yet.</param>
/// <param name="Opened">When the user last opened it, or null.</param>
public sealed record PhoneLink(
    string Id, Uri Url, string PhoneName, DateTimeOffset Sent, bool IsNew = true, DateTimeOffset? Opened = null);

/// <summary>What is kept, encrypted for this Windows user, in the secret store.</summary>
internal sealed class PhoneLinkState
{
    public string Token { get; set; } = PhoneLinkCrypto.NewSecret(32);

    public List<StoredPhone> Phones { get; set; } = [];

    /// <summary>A phone was removed and the relay may not know yet.</summary>
    public bool RemovalPending { get; set; }

    /// <summary>The last links, oldest first.</summary>
    public List<StoredLink> Links { get; set; } = [];

    /// <summary>Ids of links already received, so one the relay sends again is not shown again.</summary>
    public List<SeenLink> Seen { get; set; } = [];
}

internal sealed record StoredPhone(
    string Id, string Name, string LinkKey, string TokenHash, DateTimeOffset Added, DateTimeOffset? LastLink = null);

internal sealed record StoredLink(
    string Id, string Url, string PhoneName, DateTimeOffset Sent, bool IsNew = true, DateTimeOffset? Opened = null);

internal sealed record SeenLink(string Id, DateTimeOffset Until);

/// <summary>Everything the relay and the PC say to each other; unused fields stay null.</summary>
internal sealed class RelayMessage
{
    public string? Type { get; set; }

    public string? Id { get; set; }

    public string? Key { get; set; }

    public string? Data { get; set; }

    public string? TokenHash { get; set; }

    public string? Reply { get; set; }

    public string[]? Ids { get; set; }

    public RelayPhone[]? Phones { get; set; }

    public RelayLink[]? Links { get; set; }
}

internal sealed record RelayPhone(string Id, string TokenHash);

internal sealed record RelayLink(string Id, string Phone, string Data);

/// <summary>The encrypted part of a pairing: what the phone calls itself, and the pairing it replaces.</summary>
internal sealed record PhoneHello(string? Name, string? Replaces);

internal sealed record PcHello(string Name);

/// <summary>The encrypted part of a link. Times are milliseconds since 1970, by the phone's clock.</summary>
internal sealed record LinkContent(string? Url, long Sent, long Expires);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PhoneLinkState))]
[JsonSerializable(typeof(RelayMessage))]
[JsonSerializable(typeof(PhoneHello))]
[JsonSerializable(typeof(PcHello))]
[JsonSerializable(typeof(LinkContent))]
internal sealed partial class PhoneLinkJson : JsonSerializerContext;

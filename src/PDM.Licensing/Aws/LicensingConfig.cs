namespace PDM.Licensing.Aws;

/// <summary>
/// Compile-time licensing configuration. The public key is embedded here (not in user-editable
/// settings) so it cannot be swapped for an attacker's key without recompiling and defeating
/// the obfuscation/anti-tamper measures. Populate these after running the backend deploy:
///   - <see cref="ApiBaseUrl"/> from the CloudFormation "ApiBaseUrl" output.
///   - <see cref="PublicKeyBase64"/> from <c>admin/generate-keys.mjs</c> output.
/// </summary>
public static class LicensingConfig
{
    /// <summary>
    /// Base URL of the licensing HTTP API. Deployed via backend/licensing/deploy.ps1.
    /// </summary>
    public const string ApiBaseUrl = "https://pgwoailzqa.execute-api.ap-south-1.amazonaws.com";

    /// <summary>
    /// Base64 SubjectPublicKeyInfo of the ECDSA P-256 public key that verifies license tokens.
    /// The matching private key lives only in AWS SSM (server-side).
    /// </summary>
    public const string PublicKeyBase64 =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEPGc8VP8HPWYtXZx8TCprOaFse9iQTSypZp8pjltwA7cYRSWnNr+sNOKa92/deMvNb5NdIVB3SX1oPexTUKQS2w==";

    /// <summary>
    /// Pinned SHA-256 (hex) of <see cref="PublicKeyBase64"/>. A mismatch at runtime indicates the
    /// embedded key was swapped (an attacker attempting to sign their own tokens). Regenerate with
    /// TamperGuard.ComputePublicKeyHash after rotating keys.
    /// </summary>
    public const string PublicKeyHash =
        "B58E82BB16FC426218A5D6842DA8FAF223C44F278D2F00C4E2A5C686DBBACF0A";

    /// <summary>
    /// A fixed canary token signed by the licensing <b>private</b> key at key-generation time
    /// (see <c>admin/generate-canary.mjs</c>). At startup the client verifies this canary with the
    /// embedded public key: if an attacker swaps the public key for their own (to sign forged
    /// license tokens), the canary — signed by the real key — stops verifying, so activation is
    /// disabled. Unlike a self-referential SHA pin (which an attacker recomputes for their own key),
    /// producing a valid canary requires the server's private key. Empty = not yet configured.
    /// </summary>
    public const string LicensingCanaryToken =
        "eyJ2IjoxLCJ0eXBlIjoiY2FuYXJ5IiwibGljZW5zZUtleSI6IlBETS1DQU5BUlktMDAwMC0wMDAwLTAwMDAiLCJmaW5nZXJwcmludCI6ImNhbmFyeSIsImlzc3VlZEF0IjoiMjAyNi0wNy0yOFQxNzo0NDoxMC4xOTRaIiwibm9uY2UiOiI4MmZmYjk2ODUzZDdhNmRmMjVmMzY0OTc1M2YzNjRjNCJ9.MEYCIQCfnOwOpCjv-vivYcQ2iNM3uffagM0_6Qo7e9E3zAezoAIhAO1MYsVtiOr_SLwbGu9ONVSkmN60Fwg4SFr7GNPO68LV";

    /// <summary>
    /// Manifest URL for the stable auto-update channel. The client fetches this on every
    /// "Check for Updates" and on startup; the manifest is ECDSA-signed with the update key
    /// below. Set at build time by backend/updates/deploy.ps1.
    /// </summary>
    public const string UpdateManifestUrlStable =
        "https://pdm-updates-452359090613-aps1.s3.ap-south-1.amazonaws.com/stable/manifest.json";

    /// <summary>Beta channel manifest URL. Currently the same bucket, different prefix.</summary>
    public const string UpdateManifestUrlBeta =
        "https://pdm-updates-452359090613-aps1.s3.ap-south-1.amazonaws.com/beta/manifest.json";

    /// <summary>
    /// Manifest of the AI pack, the helper PDM downloads when the user switches on AI apps. Signed with
    /// the update key below; published by build/publish-ai-pack.ps1.
    /// </summary>
    public const string AiPackManifestUrl =
        "https://pdm-updates-452359090613-aps1.s3.ap-south-1.amazonaws.com/ai-pack/manifest.json";

    /// <summary>
    /// ECDSA P-256 public key (SubjectPublicKeyInfo, base64) that verifies update manifests.
    /// Distinct from the licensing key so update signing and license signing can be rotated
    /// independently. The private half never leaves AWS SSM.
    /// </summary>
    public const string UpdatePublicKeyBase64 =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE36qKqcbwtiJd60wJQiwGaT+vCLGXEnWcrk6Na18K8iYgEQeUKs+s7DgVRPP5Awz7p0hmjoZSUvWzjb0L1bmW5g==";

    /// <summary>True when the app was built with a configured licensing backend.</summary>
    public static bool IsConfigured =>
        ApiBaseUrl.Length > 0 && PublicKeyBase64.Length > 0;

    /// <summary>True when auto-update is configured (manifest URL + update public key both set).</summary>
    public static bool IsUpdateConfigured =>
        UpdateManifestUrlStable.Length > 0 && UpdatePublicKeyBase64.Length > 0;
}

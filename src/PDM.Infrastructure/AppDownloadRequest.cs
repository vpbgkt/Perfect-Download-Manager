namespace PDM.Infrastructure;

/// <summary>A download that a connected AI app asked for.</summary>
/// <param name="AppId">The app, kept as <see cref="PDM.Core.Models.DownloadState.RequestedByApp"/>.</param>
/// <param name="Id">The id the app already knows the request by, used for the download too.</param>
/// <param name="RequiredSha256">The checksum the file must have (lowercase hex), or null.</param>
public sealed record AppDownloadRequest(string AppId, Guid Id, string? RequiredSha256);

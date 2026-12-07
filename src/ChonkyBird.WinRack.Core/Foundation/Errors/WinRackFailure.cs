namespace ChonkyBird.WinRack.Core.Foundation.Errors;

/// <summary>
/// Represents a structured domain failure with a canonical error code and optional diagnostic metadata.
/// </summary>
/// <param name="Code">Canonical machine-readable error code.</param>
/// <param name="Detail">Optional non-localized diagnostic detail or context.</param>
/// <param name="Parameters">Optional key-value metadata associated with the failure.</param>
public readonly record struct WinRackFailure(
    WinRackErrorCode Code,
    string? Detail = null,
    IReadOnlyDictionary<string, string>? Parameters = null);

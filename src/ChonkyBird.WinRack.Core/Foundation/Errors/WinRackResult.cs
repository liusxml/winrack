using System.Diagnostics.CodeAnalysis;

namespace ChonkyBird.WinRack.Core.Foundation.Errors;

/// <summary>
/// Represents a successful outcome without an associated payload.
/// </summary>
public readonly record struct WinRackSuccess
{
    /// <summary>
    /// Gets the canonical success marker value.
    /// </summary>
    public static WinRackSuccess Instance => default;
}

/// <summary>
/// Discriminated union representing the outcome of an operation without a payload.
/// </summary>
public union WinRackResult(WinRackSuccess, WinRackFailure)
{
    /// <summary>
    /// Gets a value indicating whether the operation succeeded.
    /// </summary>
    public bool IsSuccess => this is WinRackSuccess;

    /// <summary>
    /// Gets a value indicating whether the operation failed.
    /// </summary>
    public bool IsFailure => this is WinRackFailure;

    /// <summary>
    /// Attempts to extract the failure details when the outcome is a failure.
    /// </summary>
    /// <param name="failure">When this method returns <see langword="true"/>, contains the failure value.</param>
    /// <returns><see langword="true"/> if the result represents a failure; otherwise, <see langword="false"/>.</returns>
    public bool TryGetFailure(out WinRackFailure failure)
    {
        if (this is WinRackFailure matched)
        {
            failure = matched;
            return true;
        }

        failure = default;
        return false;
    }

    /// <summary>
    /// Creates a successful <see cref="WinRackResult"/>.
    /// </summary>
    /// <returns>A successful result.</returns>
    public static WinRackResult Ok() => WinRackSuccess.Instance;

    /// <summary>
    /// Creates a successful <see cref="WinRackResult{T}"/> containing the specified value.
    /// </summary>
    /// <typeparam name="T">The payload type.</typeparam>
    /// <param name="value">The success payload value.</param>
    /// <returns>A successful typed result.</returns>
    public static WinRackResult<T> Ok<T>(T value) => new(value);

    /// <summary>
    /// Creates a failed <see cref="WinRackResult"/>.
    /// </summary>
    /// <param name="code">Canonical failure code.</param>
    /// <param name="detail">Optional diagnostic detail.</param>
    /// <param name="parameters">Optional structured parameters.</param>
    /// <returns>A failed result.</returns>
    public static WinRackResult Fail(
        WinRackErrorCode code,
        string? detail = null,
        IReadOnlyDictionary<string, string>? parameters = null)
        => new WinRackFailure(code, detail, parameters);

    /// <summary>
    /// Creates a failed <see cref="WinRackResult{T}"/>.
    /// </summary>
    /// <typeparam name="T">The payload type.</typeparam>
    /// <param name="code">Canonical failure code.</param>
    /// <param name="detail">Optional diagnostic detail.</param>
    /// <param name="parameters">Optional structured parameters.</param>
    /// <returns>A failed typed result.</returns>
    public static WinRackResult<T> Fail<T>(
        WinRackErrorCode code,
        string? detail = null,
        IReadOnlyDictionary<string, string>? parameters = null)
        => new(new WinRackFailure(code, detail, parameters));
}

/// <summary>
/// Discriminated union representing either a typed success payload or a <see cref="WinRackFailure"/>.
/// </summary>
/// <typeparam name="T">The success payload type.</typeparam>
public union WinRackResult<T>(T, WinRackFailure)
{
    /// <summary>
    /// Gets a value indicating whether the result contains a typed success payload.
    /// </summary>
    public bool IsSuccess => Value is not WinRackFailure && Value is T;

    /// <summary>
    /// Gets a value indicating whether the result contains a <see cref="WinRackFailure"/>.
    /// </summary>
    public bool IsFailure => Value is WinRackFailure;

    /// <summary>
    /// Attempts to extract the typed payload when the outcome succeeded.
    /// </summary>
    /// <param name="value">When this method returns <see langword="true"/>, contains the payload value.</param>
    /// <returns><see langword="true"/> if the result succeeded; otherwise, <see langword="false"/>.</returns>
    public bool TryGetValue([MaybeNullWhen(false)] out T value)
    {
        if (Value is not WinRackFailure && Value is T typed)
        {
            value = typed;
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Attempts to extract the failure details when the outcome failed.
    /// </summary>
    /// <param name="failure">When this method returns <see langword="true"/>, contains the failure value.</param>
    /// <returns><see langword="true"/> if the result represents a failure; otherwise, <see langword="false"/>.</returns>
    public bool TryGetFailure(out WinRackFailure failure)
    {
        if (Value is WinRackFailure matched)
        {
            failure = matched;
            return true;
        }

        failure = default;
        return false;
    }
}

using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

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
[Union]
public readonly struct WinRackResult<T> : IUnion, IEquatable<WinRackResult<T>>
{
    private readonly byte _tag;
    private readonly T? _value;
    private readonly WinRackFailure _failure;

    /// <summary>
    /// Initializes a successful <see cref="WinRackResult{T}"/> carrying the specified value.
    /// </summary>
    /// <param name="value">The success payload value (which may be <see langword="null"/> for nullable types).</param>
    public WinRackResult(T value)
    {
        _tag = 1;
        _value = value;
        _failure = default;
    }

    /// <summary>
    /// Initializes a failed <see cref="WinRackResult{T}"/> carrying the specified failure.
    /// </summary>
    /// <param name="failure">The failure value.</param>
    public WinRackResult(WinRackFailure failure)
    {
        _tag = 2;
        _value = default;
        _failure = failure;
    }

    /// <summary>
    /// Gets the boxed active case value (<typeparamref name="T"/> or <see cref="WinRackFailure"/>), or <see langword="null"/>.
    /// </summary>
    public object? Value => _tag switch
    {
        1 => _value,
        2 => _failure,
        _ => null,
    };

    /// <summary>
    /// Gets a value indicating whether the result holds a non-null case value.
    /// </summary>
    public bool HasValue => _tag switch
    {
        1 => _value is not null,
        2 => true,
        _ => false,
    };

    /// <summary>
    /// Gets a value indicating whether the result represents a successful outcome (including valid <see langword="null"/> payloads).
    /// </summary>
    public bool IsSuccess => _tag == 1;

    /// <summary>
    /// Gets a value indicating whether the result represents a <see cref="WinRackFailure"/>.
    /// </summary>
    public bool IsFailure => _tag == 2;

    /// <summary>
    /// Attempts to extract the typed payload when the outcome succeeded (including valid <see langword="null"/> payloads).
    /// </summary>
    /// <param name="value">When this method returns <see langword="true"/>, contains the payload value.</param>
    /// <returns><see langword="true"/> if the result succeeded; otherwise, <see langword="false"/>.</returns>
    public bool TryGetSuccess([MaybeNullWhen(false)] out T value)
    {
        if (_tag == 1)
        {
            value = _value!;
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Extracts a non-null typed success payload for C# union pattern matching.
    /// </summary>
    /// <param name="value">When this method returns <see langword="true"/>, contains the non-null payload value.</param>
    /// <returns><see langword="true"/> if the result succeeded and its payload is non-null; otherwise, <see langword="false"/>.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public bool TryGetValue([MaybeNullWhen(false)] out T value)
    {
        if (_tag == 1 && _value is not null)
        {
            value = _value;
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Extracts a failure value for C# union pattern matching.
    /// </summary>
    /// <param name="failure">When this method returns <see langword="true"/>, contains the failure value.</param>
    /// <returns><see langword="true"/> if the result represents a failure; otherwise, <see langword="false"/>.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public bool TryGetValue(out WinRackFailure failure)
    {
        if (_tag == 2)
        {
            failure = _failure;
            return true;
        }

        failure = default;
        return false;
    }

    /// <summary>
    /// Attempts to extract the failure details when the outcome failed.
    /// </summary>
    /// <param name="failure">When this method returns <see langword="true"/>, contains the failure value.</param>
    /// <returns><see langword="true"/> if the result represents a failure; otherwise, <see langword="false"/>.</returns>
    public bool TryGetFailure(out WinRackFailure failure) => TryGetValue(out failure);

    /// <inheritdoc />
    public bool Equals(WinRackResult<T> other)
    {
        if (_tag != other._tag)
        {
            return false;
        }

        return _tag switch
        {
            1 => EqualityComparer<T?>.Default.Equals(_value, other._value),
            2 => _failure.Equals(other._failure),
            _ => true,
        };
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is WinRackResult<T> other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => _tag switch
    {
        1 => HashCode.Combine(_tag, _value),
        2 => HashCode.Combine(_tag, _failure),
        _ => 0,
    };

    /// <summary>
    /// Compares two <see cref="WinRackResult{T}"/> instances for equality.
    /// </summary>
    public static bool operator ==(WinRackResult<T> left, WinRackResult<T> right) => left.Equals(right);

    /// <summary>
    /// Compares two <see cref="WinRackResult{T}"/> instances for inequality.
    /// </summary>
    public static bool operator !=(WinRackResult<T> left, WinRackResult<T> right) => !left.Equals(right);
}

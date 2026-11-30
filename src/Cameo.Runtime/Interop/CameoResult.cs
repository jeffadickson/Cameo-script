namespace Cameo.Runtime.Interop;

/// <summary>
/// Discriminated host result marshaled cleanly to and from Cameo's built-in <c>Result&lt;T, E&gt;</c>.
/// </summary>
public readonly record struct CameoResult<T, E>(bool IsOk, T? Value, E? Error)
{
    public static CameoResult<T, E> Ok(T value) => new(true, value, default);
    public static CameoResult<T, E> Err(E error) => new(false, default, error);
}

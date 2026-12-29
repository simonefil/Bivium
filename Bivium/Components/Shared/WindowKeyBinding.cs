namespace Bivium.Components.Shared
{
    /// <summary>Unmodified key handled by a modeless window before the Commander keyboard</summary>
    /// <param name="Key">DOM key name</param>
    /// <param name="Method">JSInvokable method of the window</param>
    /// <param name="Arguments">Arguments passed to the method</param>
    /// <param name="WhileActive">True to handle the key also with focus on the file surface, as long as the window is the active one</param>
    public sealed record WindowKeyBinding(string Key, string Method, object[] Arguments = null, bool WhileActive = false);
}

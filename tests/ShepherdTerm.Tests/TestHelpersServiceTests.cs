using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace ShepherdTerm.Tests;

/// <summary>
/// Reflection helpers for exercising private logic. The persistence services
/// (CommandLogService, SnippetService, AgentConversationStoreService, SessionPersistenceService)
/// accept a storage directory/path, so their tests should use <see cref="TempDir"/> with those
/// seams instead of <see cref="Uninitialized{T}"/>. Tests must never touch %LOCALAPPDATA%\ShepherdTerm.
/// </summary>
internal static class Priv
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    public static object? InvokeStatic(Type type, string method, params object?[] args)
    {
        var mi = type.GetMethods(All).Single(m => m.Name == method && m.GetParameters().Length == args.Length);
        try { return mi.Invoke(null, args); }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    public static object? Invoke(object target, string method, params object?[] args)
    {
        var mi = target.GetType().GetMethods(All).Single(m => m.Name == method && m.GetParameters().Length == args.Length);
        try { return mi.Invoke(target, args); }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    public static T GetStaticField<T>(Type type, string field) =>
        (T)type.GetField(field, All)!.GetValue(null)!;

    public static T GetField<T>(object target, string field) =>
        (T)target.GetType().GetField(field, All)!.GetValue(target)!;

    public static void SetField(object target, string field, object? value) =>
        target.GetType().GetField(field, All)!.SetValue(target, value);

    /// <summary>
    /// Creates an instance WITHOUT running its constructor (which would touch real user data),
    /// then initialises the named instance fields.
    /// </summary>
    public static T Uninitialized<T>(params (string Field, object? Value)[] fields)
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        foreach (var (f, v) in fields)
            SetField(obj!, f, v);
        return obj;
    }
}

/// <summary>Disposable temp directory.</summary>
internal sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sterm-tests-" + Guid.NewGuid().ToString("N"));

    public TempDir() => Directory.CreateDirectory(Path);

    public string File(string name, string content)
    {
        var p = System.IO.Path.Combine(Path, name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!);
        System.IO.File.WriteAllText(p, content);
        return p;
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch { }
    }
}

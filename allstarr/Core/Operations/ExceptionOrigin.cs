using System.Diagnostics;
using System.Text.RegularExpressions;

namespace allstarr.Core.Operations;

/// <summary>
/// Names where an exception came from (type plus the innermost Allstarr method and line), so a failure log or a
/// job's failure detail can point at the code without carrying a stack trace, paths or the message's values.
/// </summary>
public static partial class ExceptionOrigin
{
    public static string Describe(Exception exception)
    {
        var frame = Frame(exception);
        return frame == null ? exception.GetType().Name : $"{exception.GetType().Name} at {frame}";
    }

    public static string? Frame(Exception exception)
    {
        StackFrame[] frames;
        try { frames = new StackTrace(exception, fNeedFileInfo: true).GetFrames(); }
        catch (Exception) { return null; }
        string? fallback = null;
        foreach (var frame in frames)
        {
            var method = frame.GetMethod();
            var type = method?.DeclaringType;
            if (method == null || type == null) continue;
            var name = MethodName(type, method.Name);
            fallback ??= name;
            if (type.Namespace?.StartsWith("allstarr", StringComparison.Ordinal) != true) continue;
            var line = frame.GetFileLineNumber();
            return line > 0 ? $"{name} line {line}" : name;
        }
        return fallback;
    }

    private static string MethodName(Type type, string method)
    {
        // Async and iterator bodies compile to nested state machines named "<Method>d__12".
        if (method == "MoveNext" && type.DeclaringType != null && StateMachine().Match(type.Name) is { Success: true } match)
            return $"{Clean(type.DeclaringType.Name)}.{match.Groups[1].Value}";
        var lambda = StateMachine().Match(method);
        if (lambda.Success)
        {
            var owner = type.DeclaringType != null && type.Name.StartsWith('<') ? type.DeclaringType : type;
            return $"{Clean(owner.Name)}.{lambda.Groups[1].Value}";
        }
        return $"{Clean(type.Name)}.{method}";
    }

    private static string Clean(string typeName)
    {
        var tick = typeName.IndexOf('`');
        return tick < 0 ? typeName : typeName[..tick];
    }

    [GeneratedRegex(@"^<([^>]+)>")]
    private static partial Regex StateMachine();
}

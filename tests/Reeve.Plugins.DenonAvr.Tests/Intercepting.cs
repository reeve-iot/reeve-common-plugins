using System.Reflection;

namespace Reeve.Plugins.DenonAvr.Tests;

internal class Intercepting<T> : DispatchProxy where T : class
{
    private T inner = null!;
    private Func<string, object?[], object?> intercept = null!;

    public static T Wrap(T inner, Func<string, object?[], object?> intercept)
    {
        var proxy = Create<T, Intercepting<T>>();
        ((Intercepting<T>)(object)proxy).inner = inner;
        ((Intercepting<T>)(object)proxy).intercept = intercept;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        intercept(targetMethod!.Name, args ?? []) ?? targetMethod.Invoke(inner, args);
}

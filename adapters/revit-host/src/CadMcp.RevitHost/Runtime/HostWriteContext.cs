using Autodesk.Revit.DB;

namespace CadMcp.RevitHost;

/// <summary>
/// Which document the host is writing right now (STABILIZATION-01 S1, AUD-011). Entered by <see cref="OpContext.Tx{T}"/>
/// around the whole transaction group — body, commit (where dynamic updaters run) and the digest refresh — for every
/// host operation, not only bind / sync. Document-aware: a host write to one document never hides an edit of another
/// document, and outside a host transaction nothing is suppressed. Revit API calls arrive on one thread; the stack is
/// thread-static so nested transactions of the same operation stay covered.
/// </summary>
internal static class HostWriteContext
{
    [ThreadStatic] private static List<(Document Doc, string Operation)>? _stack;

    public static IDisposable Enter(Document doc, string operation)
    {
        (_stack ??= new()).Add((doc, operation));
        return new Exit(doc, operation);
    }

    public static bool IsActive(Document doc) => Find(doc) != null;

    public static string? Operation(Document doc) => Find(doc);

    private static string? Find(Document doc)
    {
        if (_stack == null) return null;
        for (var i = _stack.Count - 1; i >= 0; i--)
            if (_stack[i].Doc.Equals(doc)) return _stack[i].Operation;
        return null;
    }

    private sealed class Exit : IDisposable
    {
        private readonly Document _doc;
        private readonly string _op;
        private bool _done;
        public Exit(Document doc, string op) { _doc = doc; _op = op; }

        public void Dispose()
        {
            if (_done || _stack == null) return;
            _done = true;
            for (var i = _stack.Count - 1; i >= 0; i--)
                if (ReferenceEquals(_stack[i].Doc, _doc) && _stack[i].Operation == _op) { _stack.RemoveAt(i); return; }
        }
    }
}

using System.ComponentModel;
using System.Windows.Forms;

namespace VibeSuperTonic.Launcher.Ui.Controls;

/// <summary>
/// Tracks WinForms GDI resources (<see cref="Font"/>, <see cref="ToolTip"/>, and any
/// other <see cref="IDisposable"/> / <see cref="IComponent"/>) owned by a tab, panel,
/// or form so every allocated GDI handle is disposed deterministically in
/// <see cref="Control.Dispose(bool)"/>.
/// </summary>
internal sealed class GdiResourceTracker : IContainer
{
    private readonly List<IDisposable> _disposables = new();
    private readonly List<IComponent> _components = new();
    private readonly object _gate = new();
    private bool _disposed;

    public ComponentCollection Components
    {
        get
        {
            lock (_gate)
            {
                return new ComponentCollection(_components.ToArray());
            }
        }
    }

    public int TrackedCount
    {
        get
        {
            lock (_gate)
            {
                return _disposables.Count;
            }
        }
    }

    public void Add(IComponent? component) => Add(component, null);

    public void Add(IComponent? component, string? name)
    {
        if (component is null) return;
        lock (_gate)
        {
            if (_disposed)
            {
                component.Dispose();
                return;
            }
            if (!_components.Contains(component))
                _components.Add(component);
            if (!_disposables.Contains(component))
                _disposables.Add(component);
        }
    }

    public void Remove(IComponent? component)
    {
        if (component is null) return;
        lock (_gate)
        {
            _components.Remove(component);
            _disposables.Remove(component);
        }
    }

    public T Track<T>(T resource) where T : IDisposable
    {
        ArgumentNullException.ThrowIfNull(resource);
        lock (_gate)
        {
            if (_disposed)
            {
                resource.Dispose();
                return resource;
            }
            if (!_disposables.Contains(resource))
                _disposables.Add(resource);
            if (resource is IComponent comp && !_components.Contains(comp))
                _components.Add(comp);
        }
        return resource;
    }

    public ToolTip CreateToolTip(int autoPopDelay = 30000, int initialDelay = 400, int reshowDelay = 400)
    {
        var tip = new ToolTip(this)
        {
            AutoPopDelay = autoPopDelay,
            InitialDelay = initialDelay,
            ReshowDelay = reshowDelay,
        };
        return tip;
    }

    public Font CreateFont(Font prototype, FontStyle style) =>
        Track(new Font(prototype, style));

    public Font CreateFont(FontFamily family, float emSize, FontStyle style = FontStyle.Regular) =>
        Track(new Font(family, emSize, style));

    public void Dispose()
    {
        IDisposable[] toDispose;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            toDispose = _disposables.ToArray();
            _disposables.Clear();
            _components.Clear();
        }

        for (int i = toDispose.Length - 1; i >= 0; i--)
        {
            try { toDispose[i].Dispose(); }
            catch { /* best-effort cleanup */ }
        }
    }
}

using Avalonia.Controls;
using GeoPreviewer.PluginContracts;
using RemoteImageryPreview.Services;
using RemoteImageryPreview.UI;

namespace RemoteImageryPreview;

/// <summary>
/// Single public IGeoPlugin entry point for remote.imagery.preview.
/// Keep Activate synchronous and lightweight; Dispose releases all subscriptions, handles, and bitmaps.
/// </summary>
public sealed class RemoteImageryPlugin : IGeoPlugin
{
    private readonly object _sync = new();
    private ImageryService? _service;
    private ImageryPanelControl? _panel;
    private bool _disposed;

    public void Activate(IPluginContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _service ??= new ImageryService();
            context.RegisterPanel("imagery", () => CreatePanel(context));
        }
    }

    private Control CreatePanel(IPluginContext context)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _panel?.Dispose();
            _service ??= new ImageryService();
            _panel = new ImageryPanelControl(context, _service);
            return _panel.View;
        }
    }

    public void Dispose()
    {
        ImageryPanelControl? panel;
        ImageryService? service;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            panel = _panel;
            _panel = null;
            service = _service;
            _service = null;
        }

        panel?.Dispose();
        service?.Dispose();
    }
}

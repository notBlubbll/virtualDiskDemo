using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

public class LocalFileServer : IDisposable
{
    private readonly HttpListener _listener;
    private readonly string _root;
    private CancellationTokenSource _cts;

    public int Port { get; }
    public string Url => $"http://localhost:{Port}/";

    public LocalFileServer(string rootDirectory, int port)
    {
        _root = Path.GetFullPath(rootDirectory);
        if (!Directory.Exists(_root))
        {
            Directory.CreateDirectory(_root);
        }
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://localhost:{port}/");
        Port = port;
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _listener.Start();
        _ = ServeLoop(_cts.Token);
    }

    private async Task ServeLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch
            {
                break;
            }
            if (ctx == null)
            {
                break;
            }
            _ = Task.Run(() => Serve(ctx));
        }
    }

    private void Serve(HttpListenerContext ctx)
    {
        try
        {
            string relative = Uri.UnescapeDataString(ctx.Request.Url.AbsolutePath.TrimStart('/')).Replace('/', Path.DirectorySeparatorChar);
            string path = Path.GetFullPath(Path.Combine(_root, relative));

            if (!path.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && !path.Equals(_root, StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 403;
                ctx.Response.Close();
                return;
            }

            if (!File.Exists(path))
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                return;
            }

            using (Stream fs = File.OpenRead(path))
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength64 = fs.Length;
                ctx.Response.ContentType = "application/octet-stream";
                ctx.Response.Headers["Accept-Ranges"] = "bytes";
                fs.CopyTo(ctx.Response.OutputStream);
            }
            ctx.Response.Close();
        }
        catch
        {
            try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
        }
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
    }

    public void Dispose() => Stop();
}
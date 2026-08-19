using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NWebDav.Server.Handlers;
using NWebDav.Server.Http;
using NWebDav.Server.HttpListener;
using NWebDav.Server.Logging;
using NWebDav.Server.Stores;

namespace NWebDav.Server.HttpListener
{
    public class HttpListenerAdapter : IDisposable
    {
        public System.Net.HttpListener Listener { get; }

        public HttpListenerAdapter(System.Net.HttpListener listener)
        {
            Listener = listener;
        }

        public HttpListenerPrefixCollection Prefixes => Listener.Prefixes;

        public void Dispose()
        {
            Listener.Close();
        }
    }
}

namespace NWebDav.Server.Logging
{
    internal sealed class FileLoggerFactory : ILoggerFactory
    {
        public ILogger CreateLogger(Type type) => new FileLogger(type);
    }

    internal sealed class FileLogger : ILogger
    {
        private readonly Type _type;
        internal FileLogger(Type type) { _type = type; }
        public bool IsLogEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log(LogLevel logLevel, Func<string> messageFunc, Exception exception = null)
        {
            try
            {
                string msg = messageFunc?.Invoke() ?? "";
                string line = $"{DateTime.Now:HH:mm:ss.fff} [{logLevel}] {_type.Name}: {msg}";
                if (exception != null) line += Environment.NewLine + exception;
                System.IO.File.AppendAllText(System.IO.Path.GetTempPath() + "nwebdav.log", line + Environment.NewLine);
            }
            catch { }
        }
    }
}

namespace NWebDav.Server
{
    public class WebDavServer
    {
        private readonly IWebDavDispatcher _dispatcher;

        public WebDavServer(IStore store)
        {
            LoggerFactory.Factory = new FileLoggerFactory();
            _dispatcher = new WebDavDispatcher(store, new RequestHandlerFactory());
        }

        public async Task RunAsync(HttpListenerAdapter adapter, CancellationToken cancellationToken)
        {
            System.Net.HttpListener listener = adapter.Listener;
            listener.AuthenticationSchemes = AuthenticationSchemes.Anonymous;

            try
            {
                listener.Start();
            }
            catch (Exception)
            {
                return;
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                System.Net.HttpListenerContext listenerContext;
                try
                {
                    listenerContext = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    break;
                }

                if (listenerContext == null)
                {
                    break;
                }

                await DispatchAsync(listenerContext).ConfigureAwait(false);
            }

            listener.Close();
        }

        private async Task DispatchAsync(System.Net.HttpListenerContext listenerContext)
        {
            try
            {
                IHttpContext httpContext = listenerContext.Request.IsAuthenticated
                    ? (IHttpContext)new HttpBasicContext(listenerContext, _ => true)
                    : new HttpContext(listenerContext);

                await _dispatcher.DispatchRequestAsync(httpContext).ConfigureAwait(false);

                try
                {
                    string logPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vdisk_webdav.log");
                    string line = $"{DateTime.Now:HH:mm:ss.fff} {listenerContext.Request.HttpMethod} {listenerContext.Request.Url?.AbsolutePath} -> {(int)httpContext.Response.Status} {httpContext.Response.Status}";
                    System.IO.File.AppendAllText(logPath, line + Environment.NewLine);
                }
                catch { }

                await httpContext.CloseAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                try
                {
                    string logPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vdisk_webdav.log");
                    System.IO.File.AppendAllText(logPath, $"{DateTime.Now:HH:mm:ss.fff} {listenerContext.Request.HttpMethod} {listenerContext.Request.Url?.AbsolutePath} -> EXCEPTION {ex.GetType().Name}: {ex.Message}{Environment.NewLine}");
                }
                catch { }
                try { listenerContext.Response.Abort(); } catch { }
            }
        }
    }
}
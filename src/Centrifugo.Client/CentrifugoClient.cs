using System;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Centrifugo.Client
{
    /// <summary>
    /// Centrifugo v6 JSON 客户端。只做 connect、subscribe、心跳和收 publication。
    /// WebSocket 子协议必须是 centrifuge-json。
    /// </summary>
    public sealed class CentrifugoClient : IDisposable
    {
        const int MaxMessageBytes = 256 * 1024;
        const string SubProtocol = "centrifuge-json";

        readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        readonly Dictionary<int, TaskCompletionSource<JObject>> _pending =
            new Dictionary<int, TaskCompletionSource<JObject>>();

        int _nextId;
        int _stop;
        ClientWebSocket _socket;
        SessionEnd _endReason;

        public event EventHandler<PublicationEventArgs> PublicationReceived;

        public event EventHandler Subscribed;

        public Action<string> Log { get; set; }

        /// <summary>每次连接（含重连）前取一张新的连接票。</summary>
        public Func<Task<string>> ConnectionTokenProvider { get; set; }

        /// <summary>每次订阅（含重连）前按频道取订阅票。</summary>
        public Func<string, Task<string>> SubscriptionTokenProvider { get; set; }

        /// <summary>第一次订阅成功时完成。重连后的再次订阅不再改它。</summary>
        public Task SubscribedOnce
        {
            get { return _subscribedOnce.Task; }
        }

        readonly TaskCompletionSource<bool> _subscribedOnce = new TaskCompletionSource<bool>();

        public async Task RunAsync(string webSocketUrl, string[] channels, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(webSocketUrl))
                throw new ArgumentException("WebSocket 地址为空", "webSocketUrl");
            if (channels == null || channels.Length == 0)
                throw new ArgumentException("至少订阅一个频道", "channels");
            if (ConnectionTokenProvider == null || SubscriptionTokenProvider == null)
                throw new InvalidOperationException("未设置换票委托");

            var uri = new Uri(webSocketUrl);
            while (!cancellationToken.IsCancellationRequested && _stop == 0)
            {
                _endReason = SessionEnd.Closed;
                ClientWebSocket socket = null;
                CancellationTokenSource refreshCts = null;
                try
                {
                    var connectionToken = await ConnectionTokenProvider().ConfigureAwait(false);
                    if (string.IsNullOrEmpty(connectionToken))
                        throw new CentrifugoCommandException(0, "连接票为空");

                    socket = new ClientWebSocket();
                    socket.Options.AddSubProtocol(SubProtocol);
                    socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                    _socket = socket;
                    await socket.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
                    WriteLog("WebSocket 已打开");

                    var sessionDone = new TaskCompletionSource<bool>();
                    var receiveTask = ReceiveLoop(socket, sessionDone, cancellationToken);

                    try
                    {
                        var connectReply = await SendCommand(
                            socket,
                            "connect",
                            new JObject
                            {
                                ["token"] = connectionToken,
                                ["name"] = "centrifugo-dotnet",
                                ["version"] = "0.1"
                            },
                            cancellationToken).ConfigureAwait(false);

                        var connectBody = connectReply["connect"] as JObject;
                        var clientId = connectBody == null ? "" : (string)connectBody["client"];
                        WriteLog("已连接" + (string.IsNullOrEmpty(clientId) ? "" : " client=" + clientId));

                        for (var i = 0; i < channels.Length; i++)
                        {
                            var channel = channels[i];
                            var subscriptionToken = await SubscriptionTokenProvider(channel).ConfigureAwait(false);
                            if (string.IsNullOrEmpty(subscriptionToken))
                                throw new CentrifugoCommandException(0, "订阅票为空: " + channel);
                            await SendCommand(
                                socket,
                                "subscribe",
                                new JObject
                                {
                                    ["channel"] = channel,
                                    ["token"] = subscriptionToken
                                },
                                cancellationToken).ConfigureAwait(false);
                            WriteLog("已订阅 " + channel);
                            var subscribed = Subscribed;
                            if (subscribed != null)
                                subscribed(this, EventArgs.Empty);
                            _subscribedOnce.TrySetResult(true);
                        }

                        var ttl = connectBody == null ? 0 : connectBody.Value<int?>("ttl") ?? 0;
                        if (ttl > 90)
                        {
                            refreshCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                            Forget(RefreshLater(socket, ttl - 60, refreshCts.Token));
                        }

                        await sessionDone.Task.ConfigureAwait(false);
                    }
                    finally
                    {
                        if (refreshCts != null)
                        {
                            refreshCts.Cancel();
                            refreshCts.Dispose();
                            refreshCts = null;
                        }
                        try
                        {
                            if (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived)
                                socket.Abort();
                        }
                        catch (Exception)
                        {
                        }
                        try
                        {
                            await receiveTask.ConfigureAwait(false);
                        }
                        catch (Exception)
                        {
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (CentrifugoCommandException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (cancellationToken.IsCancellationRequested || _stop != 0)
                        break;
                    if (_endReason == SessionEnd.Refresh)
                    {
                        WriteLog("连接票即将过期，换票重连");
                        continue;
                    }
                    WriteLog("连接失败: " + ex.Message);
                }

                if (cancellationToken.IsCancellationRequested || _stop != 0)
                    break;
                if (_endReason == SessionEnd.Fatal)
                    break;
                if (_endReason == SessionEnd.Refresh)
                {
                    WriteLog("连接票即将过期，换票重连");
                    continue;
                }

                WriteLog("2 秒后重连");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _stop, 1);
            var socket = _socket;
            if (socket != null)
            {
                try
                {
                    socket.Abort();
                }
                catch (Exception)
                {
                }
            }
            _sendLock.Dispose();
        }

        async Task RefreshLater(ClientWebSocket socket, int delaySeconds, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            _endReason = SessionEnd.Refresh;
            try
            {
                socket.Abort();
            }
            catch (Exception)
            {
            }
        }

        async Task ReceiveLoop(
            ClientWebSocket socket,
            TaskCompletionSource<bool> sessionDone,
            CancellationToken cancellationToken)
        {
            try
            {
                while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
                {
                    var text = await ReadMessageAsync(socket, cancellationToken).ConfigureAwait(false);
                    if (text == null)
                        break;
                    if (text.Length == 0)
                        continue;
                    JObject frame;
                    try
                    {
                        frame = JObject.Parse(text);
                    }
                    catch (Exception ex)
                    {
                        WriteLog("无法解析帧: " + ex.Message);
                        continue;
                    }
                    if (frame.Count == 0)
                    {
                        await SendRawAsync(socket, "{}", cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    JToken idToken;
                    if (frame.TryGetValue("id", out idToken) && idToken.Type != JTokenType.Null)
                    {
                        TaskCompletionSource<JObject> pending;
                        lock (_pending)
                        {
                            _pending.TryGetValue(idToken.Value<int>(), out pending);
                        }
                        if (pending != null)
                            pending.TrySetResult(frame);
                        continue;
                    }
                    var push = frame["push"] as JObject;
                    if (push == null)
                        continue;
                    HandlePush(push);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (WebSocketException ex)
            {
                if (_endReason != SessionEnd.Refresh)
                    WriteLog("WebSocket 关闭: " + ex.Message);
            }
            catch (Exception ex)
            {
                if (_endReason != SessionEnd.Refresh && !cancellationToken.IsCancellationRequested)
                    WriteLog("接收中断: " + ex.Message);
            }
            finally
            {
                FailPending(new IOException("连接已结束"));
                sessionDone.TrySetResult(true);
            }
        }

        void HandlePush(JObject push)
        {
            var disconnect = push["disconnect"] as JObject;
            if (disconnect != null)
            {
                var code = disconnect.Value<int?>("code") ?? 0;
                var reason = (string)disconnect["reason"] ?? "";
                var reconnect = disconnect.Value<bool?>("reconnect");
                WriteLog("服务端断开 code=" + code + " reason=" + reason + " reconnect=" + (reconnect.HasValue ? reconnect.Value.ToString() : ""));
                if (reconnect == false)
                    _endReason = SessionEnd.Fatal;
                return;
            }

            var publication = push["pub"] as JObject;
            if (publication == null)
                return;
            var channel = (string)push["channel"] ?? "";
            var data = publication["data"];
            var handler = PublicationReceived;
            if (handler != null)
                handler(this, new PublicationEventArgs(channel, data));
        }

        async Task<JObject> SendCommand(
            ClientWebSocket socket,
            string method,
            JObject body,
            CancellationToken cancellationToken)
        {
            var id = Interlocked.Increment(ref _nextId);
            var pending = new TaskCompletionSource<JObject>();
            lock (_pending)
            {
                _pending[id] = pending;
            }
            var command = new JObject { ["id"] = id, [method] = body };
            try
            {
                await SendRawAsync(socket, command.ToString(Newtonsoft.Json.Formatting.None), cancellationToken)
                    .ConfigureAwait(false);
                var timeout = new CancellationTokenSource();
                var completed = await Task.WhenAny(pending.Task, Task.Delay(TimeSpan.FromSeconds(10), timeout.Token))
                    .ConfigureAwait(false);
                timeout.Cancel();
                timeout.Dispose();
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);
                if (completed != pending.Task)
                    throw new TimeoutException(method + " 超时");
                var reply = await pending.Task.ConfigureAwait(false);
                var error = reply["error"] as JObject;
                if (error != null)
                {
                    var code = error.Value<int?>("code") ?? 0;
                    var message = (string)error["message"] ?? method + " 失败";
                    throw new CentrifugoCommandException(code, message);
                }
                return reply;
            }
            finally
            {
                lock (_pending)
                {
                    _pending.Remove(id);
                }
            }
        }

        async Task SendRawAsync(ClientWebSocket socket, string text, CancellationToken cancellationToken)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (socket.State != WebSocketState.Open)
                    throw new IOException("WebSocket 未打开");
                await socket.SendAsync(
                    new ArraySegment<byte>(bytes),
                    WebSocketMessageType.Text,
                    true,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        static async Task<string> ReadMessageAsync(ClientWebSocket socket, CancellationToken cancellationToken)
        {
            var buffer = new byte[8192];
            using (var stream = new MemoryStream())
            {
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken)
                        .ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return null;
                    if (result.MessageType != WebSocketMessageType.Text)
                        throw new InvalidOperationException("收到二进制帧。连接时需要子协议 centrifuge-json");
                    if (stream.Length + result.Count > MaxMessageBytes)
                        throw new InvalidOperationException("帧超过 256KB");
                    stream.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);
                return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
            }
        }

        void FailPending(Exception error)
        {
            List<TaskCompletionSource<JObject>> waiting;
            lock (_pending)
            {
                waiting = new List<TaskCompletionSource<JObject>>(_pending.Values);
                _pending.Clear();
            }
            for (var i = 0; i < waiting.Count; i++)
                waiting[i].TrySetException(error);
        }

        static void Forget(Task task)
        {
            task.ContinueWith(
                delegate(Task finished)
                {
                    var ignored = finished.Exception;
                },
                TaskContinuationOptions.OnlyOnFaulted);
        }

        void WriteLog(string message)
        {
            var log = Log;
            if (log != null)
                log(message);
        }

        enum SessionEnd
        {
            Closed = 0,
            Refresh = 1,
            Fatal = 2
        }
    }

    public sealed class PublicationEventArgs : EventArgs
    {
        public PublicationEventArgs(string channel, JToken data)
        {
            Channel = channel ?? "";
            Data = data;
        }

        public string Channel { get; private set; }

        public JToken Data { get; private set; }
    }

    public sealed class CentrifugoCommandException : Exception
    {
        public CentrifugoCommandException(int code, string message)
            : base(message)
        {
            Code = code;
        }

        public int Code { get; private set; }
    }
}

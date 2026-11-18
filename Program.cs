using System;
using System.Collections.Generic;
using System.Configuration;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Centrifugo.Client;
using Newtonsoft.Json.Linq;

namespace centrifugo_dotnet
{
    internal class Program
    {
        static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            try
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            }
            catch (NotSupportedException)
            {
            }
            return RunAsync(args).GetAwaiter().GetResult();
        }

        static async Task<int> RunAsync(string[] args)
        {
            var options = ReadOptions(args);
            if (string.IsNullOrWhiteSpace(options.PlatformBaseUrl)
                || string.IsNullOrWhiteSpace(options.Username)
                || string.IsNullOrWhiteSpace(options.Password))
            {
                Console.WriteLine("缺少主平台地址或账号。在 App.config 填写，或使用参数：");
                Console.WriteLine("  centrifugo-dotnet.exe --platform http://127.0.0.1:8000 --ws ws://192.168.0.122:8010/connection/websocket --user 账号 --password 密码");
                return 2;
            }

            var marker = Guid.NewGuid().ToString("N");
            var title = "仿真客户端连通测试";
            var body = "个人通知频道 " + marker;
            var channel = "";
            var received = new TaskCompletionSource<bool>();

            Console.WriteLine("使用单独的联调账号。默认单会话时，这个账号再在浏览器登录会把本次平台会话踢掉。");

            using (var api = new PlatformApi(options.PlatformBaseUrl))
            using (var client = new CentrifugoClient())
            using (var cts = new CancellationTokenSource())
            {
                Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e)
                {
                    e.Cancel = true;
                    cts.Cancel();
                };

                LoginResult login;
                try
                {
                    login = await api.LoginAsync(options.Username, options.Password).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("登录失败: " + ex.Message);
                    return 3;
                }
                if (string.IsNullOrEmpty(login.AccessToken) || string.IsNullOrEmpty(login.UserId))
                {
                    Console.WriteLine("登录响应缺少 access_token 或 user.id");
                    return 3;
                }
                Console.WriteLine("已登录 user.id=" + login.UserId);

                ConnectionTicket connection;
                try
                {
                    connection = await api.GetConnectionAsync(login.AccessToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("换连接票失败: " + ex.Message);
                    return 3;
                }
                if (!connection.Enabled || string.IsNullOrEmpty(connection.Token))
                {
                    Console.WriteLine("即时通信未开启。主平台需要 ITP_RTM_ENABLED=true。");
                    return 3;
                }

                var wsUrl = string.IsNullOrWhiteSpace(options.CentrifugoWsUrl) ? connection.Url : options.CentrifugoWsUrl;
                if (string.IsNullOrWhiteSpace(wsUrl) || (wsUrl.IndexOf("ws://", StringComparison.OrdinalIgnoreCase) != 0 && wsUrl.IndexOf("wss://", StringComparison.OrdinalIgnoreCase) != 0))
                {
                    Console.WriteLine("WebSocket 地址无效。请设置 CentrifugoWsUrl，例如 ws://192.168.0.122:8010/connection/websocket");
                    return 3;
                }
                channel = "$user:" + login.UserId + ":notifications";
                Console.WriteLine("WebSocket " + wsUrl);
                Console.WriteLine("频道 " + channel);

                try
                {
                    var probe = await api.GetSubscriptionAsync(login.AccessToken, channel).ConfigureAwait(false);
                    if (!probe.Enabled || string.IsNullOrEmpty(probe.Token))
                    {
                        Console.WriteLine("订阅票为空。确认即时通信已开启，且频道是当前用户自己的通知频道。");
                        return 3;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("换订阅票失败: " + ex.Message);
                    return 3;
                }

                client.Log = delegate(string line) { Console.WriteLine(line); };
                client.ConnectionTokenProvider = delegate { return FreshConnectionToken(api, login.AccessToken); };
                client.SubscriptionTokenProvider = delegate(string ch) { return FreshSubscriptionToken(api, login.AccessToken, ch); };
                client.PublicationReceived += delegate(object sender, PublicationEventArgs e)
                {
                    PrintPublication(e);
                    if (IsSelfTest(e.Data, marker))
                        received.TrySetResult(true);
                };

                var runTask = client.RunAsync(wsUrl, new[] { channel }, cts.Token);
                await Task.WhenAny(client.SubscribedOnce, runTask).ConfigureAwait(false);
                if (!client.SubscribedOnce.IsCompleted || client.SubscribedOnce.IsFaulted || client.SubscribedOnce.IsCanceled)
                {
                    try
                    {
                        await runTask.ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("连接失败: " + ex.Message);
                    }
                    return 3;
                }

                NoticeResult notice;
                try
                {
                    notice = await api.SendToSelfAsync(login.AccessToken, title, body).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("发送自测通知失败: " + ex.Message);
                    cts.Cancel();
                    await Observe(runTask).ConfigureAwait(false);
                    return 3;
                }
                Console.WriteLine("已请求自测通知 id=" + notice.Id + " push_delivered=" + notice.PushDelivered);
                if (!notice.PushDelivered)
                    Console.WriteLine("主平台没有把这条通知送到 Centrifugo。通知仍会落库，本进程收不到推送。");

                var wait = Task.Delay(TimeSpan.FromSeconds(20));
                var arrived = await Task.WhenAny(received.Task, wait, runTask).ConfigureAwait(false);
                if (arrived == received.Task)
                    Console.WriteLine("自测通过：已收到 notification.created");
                else
                    Console.WriteLine("20 秒内没有收到这条自测通知。");

                Console.WriteLine("保持连接。Ctrl+C 退出。");
                await Observe(runTask).ConfigureAwait(false);
                return received.Task.IsCompleted ? 0 : 4;
            }
        }

        static async Task<string> FreshConnectionToken(PlatformApi api, string accessToken)
        {
            try
            {
                var ticket = await api.GetConnectionAsync(accessToken).ConfigureAwait(false);
                if (!ticket.Enabled || string.IsNullOrEmpty(ticket.Token))
                    throw new CentrifugoCommandException(0, "即时通信已关闭或连接票为空");
                return ticket.Token;
            }
            catch (PlatformApiException ex)
            {
                throw new CentrifugoCommandException(ex.Code, ex.Message);
            }
        }

        static async Task<string> FreshSubscriptionToken(PlatformApi api, string accessToken, string channel)
        {
            try
            {
                var ticket = await api.GetSubscriptionAsync(accessToken, channel).ConfigureAwait(false);
                if (!ticket.Enabled || string.IsNullOrEmpty(ticket.Token))
                    throw new CentrifugoCommandException(0, "订阅票为空");
                return ticket.Token;
            }
            catch (PlatformApiException ex)
            {
                throw new CentrifugoCommandException(ex.Code, ex.Message);
            }
        }

        static void PrintPublication(PublicationEventArgs publication)
        {
            var data = publication.Data as JObject;
            var eventType = data == null ? "" : (string)data["event_type"];
            var inner = data == null ? null : data["data"] as JObject;
            var title = inner == null ? "" : (string)inner["title"];
            var body = inner == null ? "" : (string)inner["body"];
            Console.WriteLine("收到 channel=" + publication.Channel + " event_type=" + eventType);
            if (!string.IsNullOrEmpty(title) || !string.IsNullOrEmpty(body))
                Console.WriteLine("  title=" + title);
            if (!string.IsNullOrEmpty(body))
                Console.WriteLine("  body=" + body);
            if (publication.Data != null)
                Console.WriteLine(publication.Data.ToString(Newtonsoft.Json.Formatting.Indented));
        }

        static bool IsSelfTest(JToken data, string marker)
        {
            var obj = data as JObject;
            if (obj == null)
                return false;
            if ((string)obj["event_type"] != "notification.created")
                return false;
            var inner = obj["data"] as JObject;
            var body = inner == null ? "" : (string)inner["body"];
            return body != null && body.IndexOf(marker, StringComparison.Ordinal) >= 0;
        }

        static async Task Observe(Task runTask)
        {
            try
            {
                await runTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Console.WriteLine("连接结束: " + ex.Message);
            }
        }

        static DemoOptions ReadOptions(string[] args)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (!arg.StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
                    continue;
                map[arg.Substring(2)] = args[i + 1];
                i++;
            }
            return new DemoOptions
            {
                PlatformBaseUrl = Pick(map, "platform", "PlatformBaseUrl"),
                CentrifugoWsUrl = Pick(map, "ws", "CentrifugoWsUrl"),
                Username = Pick(map, "user", "Username"),
                Password = Pick(map, "password", "Password")
            };
        }

        static string Pick(Dictionary<string, string> args, string argName, string settingName)
        {
            string value;
            if (args.TryGetValue(argName, out value) && !string.IsNullOrWhiteSpace(value))
                return value.Trim();
            var setting = ConfigurationManager.AppSettings[settingName];
            return setting == null ? "" : setting.Trim();
        }

        sealed class DemoOptions
        {
            public string PlatformBaseUrl { get; set; }
            public string CentrifugoWsUrl { get; set; }
            public string Username { get; set; }
            public string Password { get; set; }
        }
    }
}

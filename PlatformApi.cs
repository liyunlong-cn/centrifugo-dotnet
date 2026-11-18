using System;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace centrifugo_dotnet
{
    sealed class PlatformApi : IDisposable
    {
        readonly HttpClient _http;
        readonly string _baseUrl;

        public PlatformApi(string baseUrl)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
                throw new ArgumentException("主平台地址为空", "baseUrl");
            _baseUrl = baseUrl.TrimEnd('/');
            _http = new HttpClient();
            _http.Timeout = TimeSpan.FromSeconds(15);
        }

        public async Task<LoginResult> LoginAsync(string username, string password)
        {
            var body = new JObject
            {
                ["username"] = username,
                ["password"] = password
            };
            var data = await PostAsync("/api/sys/v1/auth/login", body, null).ConfigureAwait(false);
            var user = data["user"] as JObject;
            if (user == null)
                throw new PlatformApiException(0, "登录响应没有 user");
            return new LoginResult
            {
                AccessToken = (string)data["access_token"] ?? "",
                UserId = AsId(user["id"])
            };
        }

        public async Task<ConnectionTicket> GetConnectionAsync(string accessToken)
        {
            var data = await GetAsync("/api/rtm/v4/token", accessToken).ConfigureAwait(false);
            return new ConnectionTicket
            {
                Enabled = data.Value<bool?>("enabled") ?? false,
                Url = (string)data["url"] ?? "",
                Token = (string)data["token"] ?? ""
            };
        }

        public async Task<SubscriptionTicket> GetSubscriptionAsync(string accessToken, string channel)
        {
            var path = "/api/rtm/v4/subscription-token?channel=" + Uri.EscapeDataString(channel);
            var data = await GetAsync(path, accessToken).ConfigureAwait(false);
            return new SubscriptionTicket
            {
                Enabled = data.Value<bool?>("enabled") ?? false,
                Token = (string)data["token"] ?? ""
            };
        }

        public async Task<NoticeResult> SendToSelfAsync(string accessToken, string title, string body)
        {
            var payload = new JObject
            {
                ["title"] = title,
                ["body"] = body
            };
            var data = await PostAsync("/api/rtm/v4/notices/self", payload, accessToken).ConfigureAwait(false);
            return new NoticeResult
            {
                Id = AsId(data["id"]),
                PushDelivered = data.Value<bool?>("push_delivered") ?? false
            };
        }

        public void Dispose()
        {
            _http.Dispose();
        }

        async Task<JObject> GetAsync(string path, string accessToken)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, _baseUrl + path))
            {
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + accessToken);
                return await SendAsync(request).ConfigureAwait(false);
            }
        }

        async Task<JObject> PostAsync(string path, JObject body, string accessToken)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Post, _baseUrl + path))
            {
                if (!string.IsNullOrEmpty(accessToken))
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + accessToken);
                request.Content = new StringContent(body.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json");
                return await SendAsync(request).ConfigureAwait(false);
            }
        }

        async Task<JObject> SendAsync(HttpRequestMessage request)
        {
            using (var response = await _http.SendAsync(request).ConfigureAwait(false))
            {
                var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                JObject jo;
                try
                {
                    jo = JObject.Parse(text);
                }
                catch (Exception)
                {
                    throw new PlatformApiException((int)response.StatusCode, "主平台返回的不是 JSON: " + Trim(text));
                }
                var code = jo.Value<int?>("code") ?? -1;
                if (!response.IsSuccessStatusCode || code != 0)
                {
                    var message = (string)jo["message"];
                    if (string.IsNullOrEmpty(message))
                        message = "HTTP " + (int)response.StatusCode;
                    throw new PlatformApiException(code, message);
                }
                var data = jo["data"] as JObject;
                if (data == null)
                    throw new PlatformApiException(code, "响应没有 data");
                return data;
            }
        }

        static string AsId(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null)
                throw new PlatformApiException(0, "响应缺少 id");
            return token.Type == JTokenType.String ? (string)token : token.ToString();
        }

        static string Trim(string text)
        {
            if (string.IsNullOrEmpty(text))
                return "";
            text = text.Replace("\r", " ").Replace("\n", " ");
            return text.Length <= 180 ? text : text.Substring(0, 180);
        }
    }

    sealed class LoginResult
    {
        public string AccessToken { get; set; }
        public string UserId { get; set; }
    }

    sealed class ConnectionTicket
    {
        public bool Enabled { get; set; }
        public string Url { get; set; }
        public string Token { get; set; }
    }

    sealed class SubscriptionTicket
    {
        public bool Enabled { get; set; }
        public string Token { get; set; }
    }

    sealed class NoticeResult
    {
        public string Id { get; set; }
        public bool PushDelivered { get; set; }
    }

    sealed class PlatformApiException : Exception
    {
        public PlatformApiException(int code, string message)
            : base(message)
        {
            Code = code;
        }

        public int Code { get; private set; }
    }
}

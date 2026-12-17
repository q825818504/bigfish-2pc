using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace LeaguePatchCollection.RiotHelperLib
{
    /// <summary>
    /// 直接通过 LCU 本地接口开局，绕开前端 Play 按钮的 Vanguard 门禁。
    ///
    /// 背景：客户端把 Play 置灰是因为 rcp-be-lol-vanguard 报告
    /// {"state":"IN_PROGRESS","vanguardStatus":0}，那是纯前端判定；
    /// 后端 gatekeeper 只对**排位**队列要求 Vanguard（400 返回 GATEKEEPER_RESTRICTED），
    /// 非排位（实测 450 极地大乱斗）可以直接开匹配。
    /// </summary>
    public static class LcuQueue
    {
        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            };
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        }

        private static async Task<(int Port, string Password)?> ResolveAsync()
        {
            if (!await LcuProbe.WaitUntilReadyAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false))
                return null;
            if (LcuProbe.Port <= 0 || string.IsNullOrEmpty(LcuProbe.Password))
                return null;
            return (LcuProbe.Port, LcuProbe.Password!);
        }

        private static async Task<(int Status, string Body)> CallAsync(int port, string password,
            HttpMethod method, string path, string? json = null)
        {
            var url = $"https://127.0.0.1:{port}{path}";
            using var req = new HttpRequestMessage(method, url);
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes("riot:" + password));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (json != null)
                req.Content = new StringContent(json, Encoding.UTF8, "application/json");

            try
            {
                using var resp = await Http.SendAsync(req).ConfigureAwait(false);
                var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                return ((int)resp.StatusCode, body);
            }
            catch (Exception ex)
            {
                return (-1, ex.Message);
            }
        }

        /// <summary>
        /// 建房间并开始匹配。成功时立刻取消搜索、退出房间，只把结果写进日志。
        /// 注意：这里只做“验证可否开局”，不会真的把你留在队列里。
        /// </summary>
        public static async Task<string> ProbeAsync(int queueId)
        {
            var res = await ResolveAsync().ConfigureAwait(false);
            if (res == null) return "[error] LCU 未就绪";
            var (port, pwd) = res.Value;

            var create = await CallAsync(port, pwd, HttpMethod.Post, "/lol-lobby/v2/lobby",
                JsonSerializer.Serialize(new { queueId })).ConfigureAwait(false);
            if (create.Status != 200)
            {
                await CallAsync(port, pwd, HttpMethod.Delete, "/lol-lobby/v2/lobby").ConfigureAwait(false);
                return $"[error] 建房失败 {create.Status} {Trim(create.Body)}";
            }

            var search = await CallAsync(port, pwd, HttpMethod.Post, "/lol-lobby/v2/lobby/matchmaking/search").ConfigureAwait(false);

            // 立刻回滚，不留队列
            await CallAsync(port, pwd, HttpMethod.Delete, "/lol-lobby/v2/lobby/matchmaking/search").ConfigureAwait(false);
            await Task.Delay(300).ConfigureAwait(false);
            await CallAsync(port, pwd, HttpMethod.Delete, "/lol-lobby/v2/lobby").ConfigureAwait(false);

            if (search.Status is 200 or 204)
                return $"[ok] queue={queueId} 可以开局（已回滚）";

            var msg = Trim(search.Body);
            if (msg.Contains("GATEKEEPER_RESTRICTED"))
                return $"[blocked] queue={queueId} 被 gatekeeper 拦截（排位需要 Vanguard）";
            return $"[error] queue={queueId} 搜索失败 {search.Status} {msg}";
        }

        /// <summary>直接开始匹配，不自动取消。成功后会留在队列里。</summary>
        public static async Task<string> StartAsync(int queueId)
        {
            var res = await ResolveAsync().ConfigureAwait(false);
            if (res == null) return "[error] LCU 未就绪";
            var (port, pwd) = res.Value;

            var create = await CallAsync(port, pwd, HttpMethod.Post, "/lol-lobby/v2/lobby",
                JsonSerializer.Serialize(new { queueId })).ConfigureAwait(false);
            if (create.Status != 200)
                return $"[error] 建房失败 {create.Status} {Trim(create.Body)}";

            var search = await CallAsync(port, pwd, HttpMethod.Post, "/lol-lobby/v2/lobby/matchmaking/search").ConfigureAwait(false);
            if (search.Status is 200 or 204)
                return $"[ok] queue={queueId} 已开始匹配";

            var msg = Trim(search.Body);
            if (msg.Contains("GATEKEEPER_RESTRICTED"))
                return $"[blocked] queue={queueId} 被 gatekeeper 拦截（排位需要 Vanguard）";
            return $"[error] queue={queueId} 搜索失败 {search.Status} {msg}";
        }

        private static string Trim(string s) => s.Length <= 160 ? s : s[..160];
    }
}

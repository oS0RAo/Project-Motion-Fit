using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using UnityEngine;
using UnityEngine.Networking;

public class LlmClient : MonoBehaviour
{
    [Header("Connection")]
    public string baseUrl = "https://generativelanguage.googleapis.com/v1beta";
    public string apiKey = "";
    [Tooltip("Model ID หลัก ดูชื่อจริงได้จากเมนู List Available Models")]
    public string model = "gemini-3.8-flash";
    [Tooltip("รุ่นสำรอง รุ่นที่ขึ้น 404 จะถูกข้ามอัตโนมัติ")]
    public string[] fallbackModels = { "gemini-flash-lite-latest", "gemini-2.5-flash" };

    [Header("Token Saving")]
    [Tooltip("จำกัดความยาวคำตอบ (นับรวม Token ที่โมเดลใช้คิด)")]
    [Min(64)] public int maxOutputTokens = 256;
    [Range(0f, 2f)] public float temperature = 0.9f;
    [Tooltip("จำนวนข้อความเก่าที่ส่งไปด้วย ไม่รวมข้อความล่าสุดของผู้เล่น")]
    [Range(0, 20)] public int maxHistoryMessages = 6;
    [Min(40)] public int maxCharsPerHistoryMessage = 250;
    [Min(20)] public int maxPlayerChars = 200;
    [Tooltip("ใช้กับรุ่น gemini-3: minimal ใช้ Token น้อยที่สุด")]
    public string thinkingLevel = "minimal";
    public bool sendThinkingConfig = true;
    public bool compactSystemPrompt = true;

    [Header("Reliability")]
    [Min(5)] public int timeoutSeconds = 30;
    [Range(1, 3)] public int attemptsPerModel = 1;
    [Range(1, 8)] public int maxRequestsPerMessage = 3;
    [Min(0f)] public float busyCooldownSeconds = 60f;
    [Min(0f)] public float quotaCooldownSeconds = 120f;
    [Min(0f)] public float authCooldownSeconds = 300f;
    public bool logRequests = true;

    [Header("Offline Replies (ไม่เสีย Token)")]
    public string[] offlineReplies =
    {
        "เอ๊ะ... เมื่อกี้ใจลอยไปไหนนะ พูดใหม่อีกทีได้ไหมจ๊ะ",
        "*วุ่นอยู่กับหม้อยา* เดี๋ยวนะ ๆ ถามใหม่อีกทีสิ",
        "หูอื้อไปแป๊บ! ลองพูดอีกรอบนะ",
        "อืม... ขอคิดก่อนนะ เดี๋ยวค่อยมาคุยกันใหม่"
    };

    /// <summary>true ถ้าคำตอบล่าสุดเป็นคำตอบสำรอง (ไม่ได้มาจาก AI)</summary>
    public bool LastReplyWasOffline { get; private set; }

    readonly Dictionary<string, float> blockedUntil = new();
    readonly HashSet<string> deadModels = new();
    readonly Dictionary<string, string> thinkingOverride = new(); // ค่า null = ไม่ส่ง thinkingConfig
    float globalBlockedUntil = -1f;

    float Now => Time.realtimeSinceStartup;

    enum FailKind { None, Network, Busy, Quota, NotFound, Auth, Thinking, BadRequest, Safety, Empty, Ui }

    // ==================== Public API ====================

    public async Awaitable<string> SendStreamAsync(
        string systemPrompt,
        List<ChatMessage> history,
        Action<string> onChunk,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await SendCoreAsync(systemPrompt, history, onChunk, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw; // ผู้เล่นปิดบทสนทนาเอง ให้ DialogueUI จัดการตามเดิม
        }
        catch (Exception e)
        {
            Debug.LogException(e);
            return Offline(onChunk, "Exception ที่ไม่คาดคิด: " + e.Message);
        }
    }

    async Awaitable<string> SendCoreAsync(
        string systemPrompt,
        List<ChatMessage> history,
        Action<string> onChunk,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        LastReplyWasOffline = false;

        if (string.IsNullOrWhiteSpace(apiKey))
            return Offline(onChunk, "ยังไม่ได้ใส่ API Key");

        if (Now < globalBlockedUntil)
            return Offline(onChunk, $"API Key ถูกพักอีก {globalBlockedUntil - Now:0} วินาที");

        List<ChatMessage> messages = PrepareHistory(history);
        if (messages.Count == 0)
            return Offline(onChunk, "ไม่มีข้อความผู้เล่น");

        string system = compactSystemPrompt ? Compact(systemPrompt) : systemPrompt;

        List<string> models = CandidateModels();
        if (models.Count == 0)
            return Offline(onChunk, "ทุกโมเดลกำลังพักหรือใช้ไม่ได้");

        int requests = 0;

        foreach (string modelId in models)
        {
            int tries = 0;
            bool boosted = false;
            bool again = true;

            while (again)
            {
                again = false;

                if (requests >= maxRequestsPerMessage)
                    return Offline(onChunk, "ส่งคำขอครบจำนวนที่กำหนดแล้ว");

                requests++;
                tries++;

                int tokens = boosted ? maxOutputTokens * 2 : maxOutputTokens;
                string body = BuildBody(system, messages, modelId, tokens);

                if (logRequests)
                    Debug.Log($"[LlmClient] {modelId} | ส่ง {messages.Count} ข้อความ | " +
                              $"body {body.Length} ตัวอักษร | maxOut {tokens}");

                AttemptResult r = await SendOnceAsync(modelId, body, onChunk, ct);

                if (r.ok)
                {
                    blockedUntil.Remove(modelId);
                    return r.text;
                }

                // ข้อความขึ้นจอไปบางส่วนแล้ว ใช้ส่วนนั้นเลย ไม่ลองใหม่ให้ข้อความซ้ำ
                if (r.gotText)
                {
                    Debug.LogWarning($"[LlmClient] {modelId} ขาดกลางทาง ใช้ข้อความที่ได้มา\n{r.error}");
                    return r.text;
                }

                Debug.LogWarning($"[LlmClient] {modelId} → {r.kind}\n{r.error}");

                switch (r.kind)
                {
                    case FailKind.Auth:
                        globalBlockedUntil = Now + authCooldownSeconds;
                        return Offline(onChunk, "API Key ใช้ไม่ได้ ตรวจ Key ใน Inspector");

                    case FailKind.Safety:
                    case FailKind.Ui:
                        return Offline(onChunk, r.kind.ToString());

                    case FailKind.NotFound:
                        deadModels.Add(modelId);
                        Debug.LogWarning($"[LlmClient] ข้าม {modelId} ถาวร (ไม่พบโมเดล/ไม่มีสิทธิ์)");
                        break;

                    case FailKind.Quota:
                        Block(modelId, quotaCooldownSeconds);
                        break;

                    case FailKind.Thinking:
                        again = DowngradeThinking(modelId);
                        break;

                    case FailKind.Empty:
                        if (!boosted) { boosted = true; again = true; }
                        break;

                    case FailKind.Busy:
                        if (tries < attemptsPerModel)
                        {
                            await Awaitable.WaitForSecondsAsync(1f + UnityEngine.Random.value, ct);
                            again = true;
                        }
                        else
                        {
                            Block(modelId, busyCooldownSeconds);
                        }
                        break;

                        // Network, BadRequest → ไปรุ่นถัดไป
                }
            }
        }

        return Offline(onChunk, "ไม่มีโมเดลไหนตอบได้ในตอนนี้");
    }

    // ==================== Offline reply ====================

    string Offline(Action<string> onChunk, string reason)
    {
        LastReplyWasOffline = true;
        Debug.LogWarning($"[LlmClient] ใช้คำตอบสำรอง (ไม่เสีย Token): {reason}");

        string line = (offlineReplies != null && offlineReplies.Length > 0)
            ? offlineReplies[UnityEngine.Random.Range(0, offlineReplies.Length)]
            : "...";

        if (string.IsNullOrWhiteSpace(line))
            line = "...";

        try { onChunk?.Invoke(line); }
        catch (Exception e) { Debug.LogException(e); }

        return line;
    }

    // ==================== Model selection ====================

    List<string> CandidateModels()
    {
        var list = new List<string>();
        AddModel(list, model);

        if (fallbackModels != null)
            foreach (string f in fallbackModels)
                AddModel(list, f);

        list.RemoveAll(m =>
            deadModels.Contains(m) ||
            (blockedUntil.TryGetValue(m, out float t) && Now < t));

        return list;
    }

    void Block(string modelId, float seconds)
    {
        blockedUntil[modelId] = Now + seconds;
        Debug.LogWarning($"[LlmClient] พัก {modelId} {seconds:0} วินาที");
    }

    static void AddModel(List<string> list, string raw)
    {
        string id = NormalizeModel(raw);
        if (!string.IsNullOrEmpty(id) && !list.Contains(id))
            list.Add(id);
    }

    static string NormalizeModel(string raw)
    {
        string m = (raw ?? "").Trim();
        if (m.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
            m = m.Substring(7);
        return Regex.Replace(m.ToLowerInvariant(), @"\s+", "-");
    }

    // ==================== Thinking config ====================

    string ThinkingJson(string modelId)
    {
        if (!sendThinkingConfig)
            return null;

        if (thinkingOverride.TryGetValue(modelId, out string o))
            return o;

        if (modelId.StartsWith("gemini-3"))
        {
            return string.IsNullOrWhiteSpace(thinkingLevel)
                ? null
                : "{\"thinkingLevel\":" + JsonString(thinkingLevel.Trim().ToLowerInvariant()) + "}";
        }

        if (modelId.Contains("pro"))
            return null; // รุ่น Pro ปิดการคิดไม่ได้

        return "{\"thinkingBudget\":0}";
    }

    // ถ้าโมเดลไม่รับค่า thinking: minimal → low → ไม่ส่งเลย
    bool DowngradeThinking(string modelId)
    {
        string current = ThinkingJson(modelId);
        if (current == null)
            return false; // ไม่ได้ส่งอยู่แล้ว แสดงว่าเป็นปัญหาอื่น

        thinkingOverride[modelId] =
            modelId.StartsWith("gemini-3") && !current.Contains("\"low\"")
                ? "{\"thinkingLevel\":\"low\"}"
                : null;

        Debug.LogWarning($"[LlmClient] {modelId} ปรับ thinking เป็น {thinkingOverride[modelId] ?? "ไม่ส่ง"}");
        return true;
    }

    // ==================== History trimming ====================

    List<ChatMessage> PrepareHistory(List<ChatMessage> history)
    {
        var result = new List<ChatMessage>();
        if (history == null || history.Count == 0)
            return result;

        ChatMessage last = history[history.Count - 1];
        if (last == null || string.IsNullOrWhiteSpace(last.content))
            return result;

        var offline = new HashSet<string>();
        if (offlineReplies != null)
            foreach (string s in offlineReplies)
                if (!string.IsNullOrWhiteSpace(s)) offline.Add(s.Trim());

        var past = new List<ChatMessage>();

        for (int i = 0; i < history.Count - 1; i++)
        {
            ChatMessage m = history[i];
            if (m == null || string.IsNullOrWhiteSpace(m.content))
                continue;

            bool isModel = IsModelRole(m.role);

            // ไม่ส่งคำตอบสำรอง และคำถามที่ไม่ได้คำตอบจริง
            if (isModel && offline.Contains(m.content.Trim()))
            {
                if (past.Count > 0 && past[past.Count - 1].role == "user")
                    past.RemoveAt(past.Count - 1);
                continue;
            }

            past.Add(new ChatMessage(
                isModel ? "model" : "user",
                Clip(m.content, maxCharsPerHistoryMessage)));
        }

        int start = Mathf.Max(0, past.Count - maxHistoryMessages);
        while (start < past.Count && past[start].role == "model")
            start++; // ประวัติต้องเริ่มด้วยข้อความผู้เล่น

        for (int i = start; i < past.Count; i++)
            AppendMerged(result, past[i]);

        AppendMerged(result, new ChatMessage("user", Clip(last.content, maxPlayerChars)));
        return result;
    }

    static bool IsModelRole(string role) => role == "assistant" || role == "model";

    // รวมข้อความ role เดียวกันที่อยู่ติดกัน
    static void AppendMerged(List<ChatMessage> list, ChatMessage m)
    {
        int n = list.Count;
        if (n > 0 && list[n - 1].role == m.role)
            list[n - 1] = new ChatMessage(m.role, list[n - 1].content + "\n" + m.content);
        else
            list.Add(m);
    }

    static string Clip(string s, int max)
    {
        s = (s ?? "").Trim();
        if (s.Length <= max)
            return s;

        if (char.IsHighSurrogate(s[max - 1]))
            max--;

        return s.Substring(0, max) + "…";
    }

    static string Compact(string s)
    {
        if (string.IsNullOrWhiteSpace(s))
            return "";

        s = Regex.Replace(s, @"[ \t]+", " ");
        s = Regex.Replace(s, @"\s*\n\s*", "\n");
        return s.Trim();
    }

    // ==================== Single request ====================

    async Awaitable<AttemptResult> SendOnceAsync(
        string modelId, string body, Action<string> onChunk, CancellationToken ct)
    {
        string url =
            $"{baseUrl.TrimEnd('/')}/models/{Uri.EscapeDataString(modelId)}" +
            ":streamGenerateContent?alt=sse";

        var handler = new GeminiStreamHandler(onChunk);

        using var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST);
        request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body));
        request.downloadHandler = handler;
        request.SetRequestHeader("Content-Type", "application/json");
        request.SetRequestHeader("x-goog-api-key", apiKey.Trim());
        request.timeout = Mathf.Max(5, timeoutSeconds);

        bool finished = false;
        try
        {
            UnityWebRequestAsyncOperation op = request.SendWebRequest();
            while (!op.isDone)
            {
                await Awaitable.NextFrameAsync(ct);
                if (handler.CallbackError != null) break;
            }
            finished = op.isDone;
        }
        finally
        {
            if (!finished) request.Abort();
        }

        if (handler.CallbackError != null)
            return AttemptResult.Fail(FailKind.Ui,
                $"Error ตอนแสดงข้อความ: {handler.CallbackError.Message}", handler.Text);

        if (request.result != UnityWebRequest.Result.Success)
        {
            long code = request.responseCode;
            string detail = ExtractErrorMessage(handler.Raw);
            string msg = $"HTTP {code}: {request.error}" +
                         (string.IsNullOrEmpty(detail) ? "" : $"\nDetail: {detail}");
            return AttemptResult.Fail(Classify(code, msg), msg, handler.Text);
        }

        if (!string.IsNullOrEmpty(handler.ApiError))
            return AttemptResult.Fail(
                Classify(handler.ApiErrorCode, handler.ApiError), handler.ApiError, handler.Text);

        string text = handler.Text.Trim();
        if (text.Length > 0)
            return AttemptResult.Success(text);

        string fr = handler.FinishReason;
        bool safety = !string.IsNullOrEmpty(handler.BlockReason) ||
                      fr == "SAFETY" || fr == "PROHIBITED_CONTENT" ||
                      fr == "BLOCKLIST" || fr == "SPII";

        return AttemptResult.Fail(
            safety ? FailKind.Safety : FailKind.Empty,
            $"ไม่มีข้อความตอบกลับ FinishReason={fr}, BlockReason={handler.BlockReason}",
            "");
    }

    static FailKind Classify(long code, string msg)
    {
        string m = msg ?? "";

        if (code == 401 || m.Contains("API_KEY") || m.Contains("API key"))
            return FailKind.Auth;
        if (code == 403 || code == 404 || m.Contains("NOT_FOUND"))
            return FailKind.NotFound;
        if (code == 429 || m.Contains("RESOURCE_EXHAUSTED"))
            return FailKind.Quota;
        if (code == 400 && m.IndexOf("thinking", StringComparison.OrdinalIgnoreCase) >= 0)
            return FailKind.Thinking;
        if (code == 0)
            return FailKind.Network;
        if (code >= 500 || m.Contains("UNAVAILABLE") || m.Contains("INTERNAL"))
            return FailKind.Busy;

        return FailKind.BadRequest;
    }

    // ==================== Request body ====================

    string BuildBody(string systemPrompt, List<ChatMessage> messages, string modelId, int maxTokens)
    {
        var sb = new StringBuilder(1024);
        sb.Append('{');

        if (!string.IsNullOrWhiteSpace(systemPrompt))
            sb.Append("\"systemInstruction\":{\"parts\":[{\"text\":")
              .Append(JsonString(systemPrompt)).Append("}]},");

        sb.Append("\"contents\":[");
        for (int i = 0; i < messages.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("{\"role\":\"").Append(messages[i].role)
              .Append("\",\"parts\":[{\"text\":")
              .Append(JsonString(messages[i].content)).Append("}]}");
        }

        sb.Append("],\"generationConfig\":{\"maxOutputTokens\":")
          .Append(maxTokens.ToString(CultureInfo.InvariantCulture))
          .Append(",\"temperature\":")
          .Append(Mathf.Clamp(temperature, 0f, 2f).ToString("0.###", CultureInfo.InvariantCulture));

        string thinking = ThinkingJson(modelId);
        if (thinking != null)
            sb.Append(",\"thinkingConfig\":").Append(thinking);

        sb.Append("}}");
        return sb.ToString();
    }

    static string JsonString(string s)
    {
        var sb = new StringBuilder(s.Length + 16);
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    static string ExtractErrorMessage(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        string json = raw.Trim();
        if (json.StartsWith("[")) json = json.TrimStart('[').TrimEnd(']').Trim();

        try
        {
            var w = JsonUtility.FromJson<StreamResponse>(json);
            if (w?.error != null && !string.IsNullOrEmpty(w.error.message))
                return $"{w.error.code} {w.error.status}: {w.error.message}";
        }
        catch { }

        return raw.Length > 1000 ? raw.Substring(0, 1000) : raw;
    }

    // ==================== Debug tools (คลิกขวาที่หัว Component ระหว่าง Play) ====================

    [ContextMenu("List Available Models (Play Mode)")]
    async void ListAvailableModels()
    {
        if (!Application.isPlaying) { Debug.LogWarning("[LlmClient] กด Play ก่อน"); return; }

        using var req = UnityWebRequest.Get($"{baseUrl.TrimEnd('/')}/models?pageSize=200");
        req.SetRequestHeader("x-goog-api-key", apiKey.Trim());

        UnityWebRequestAsyncOperation op = req.SendWebRequest();
        while (!op.isDone) await Awaitable.NextFrameAsync();

        if (req.result != UnityWebRequest.Result.Success)
        {
            Debug.LogWarning($"[LlmClient] ดึงรายชื่อไม่ได้ HTTP {req.responseCode}\n{req.downloadHandler.text}");
            return;
        }

        var sb = new StringBuilder("[LlmClient] Model ID ที่ API Key นี้ใช้ได้:\n");
        foreach (Match m in Regex.Matches(req.downloadHandler.text, "\"name\"\\s*:\\s*\"models/([^\"]+)\""))
            if (m.Groups[1].Value.StartsWith("gemini"))
                sb.AppendLine(m.Groups[1].Value);

        Debug.Log(sb.ToString());
    }

    [ContextMenu("Test All Models (Play Mode)")]
    async void TestAllModels()
    {
        if (!Application.isPlaying) { Debug.LogWarning("[LlmClient] กด Play ก่อน"); return; }

        var msgs = new List<ChatMessage> { new ChatMessage("user", "ตอบคำเดียวว่า OK") };
        var ids = new List<string>();
        AddModel(ids, model);
        if (fallbackModels != null) foreach (string f in fallbackModels) AddModel(ids, f);

        foreach (string id in ids)
        {
            AttemptResult r = await SendOnceAsync(
                id, BuildBody("", msgs, id, maxOutputTokens), null, destroyCancellationToken);

            if (r.ok) Debug.Log($"[Test] {id} = ใช้ได้ → {r.text}");
            else Debug.LogWarning($"[Test] {id} = {r.kind}\n{r.error}");
        }
    }

    // ==================== Types ====================

    sealed class AttemptResult
    {
        public bool ok, gotText;
        public string text, error;
        public FailKind kind;

        public static AttemptResult Success(string t) =>
            new AttemptResult { ok = true, text = t, kind = FailKind.None };

        public static AttemptResult Fail(FailKind kind, string error, string partial)
        {
            string p = (partial ?? "").Trim();
            return new AttemptResult { kind = kind, error = error, text = p, gotText = p.Length > 0 };
        }
    }

    [Serializable]
    class StreamResponse
    {
        public Candidate[] candidates;
        public PromptFeedback promptFeedback;
        public ApiError error;
    }
    [Serializable] class Candidate { public Content content; public string finishReason; }
    [Serializable] class Content { public Part[] parts; }
    [Serializable] class Part { public string text; public bool thought; }
    [Serializable] class PromptFeedback { public string blockReason; }
    [Serializable] class ApiError { public int code; public string message; public string status; }

    sealed class GeminiStreamHandler : DownloadHandlerScript
    {
        readonly Decoder decoder = new UTF8Encoding(false).GetDecoder();
        readonly StringBuilder line = new(), eventData = new(), raw = new(), text = new();
        readonly Action<string> onChunk;
        char[] chars = new char[8192];

        public string Text => text.ToString();
        public string Raw => raw.ToString();
        public string FinishReason { get; private set; }
        public string BlockReason { get; private set; }
        public string ApiError { get; private set; }
        public int ApiErrorCode { get; private set; }
        public Exception CallbackError { get; private set; }

        public GeminiStreamHandler(Action<string> onChunk) : base(new byte[16 * 1024])
        {
            this.onChunk = onChunk;
        }

        protected override bool ReceiveData(byte[] data, int len)
        {
            if (data == null || len <= 0) return true;
            int need = decoder.GetCharCount(data, 0, len, false);
            if (chars.Length < need) chars = new char[need];
            Feed(chars, decoder.GetChars(data, 0, len, chars, 0, false));
            return CallbackError == null;
        }

        protected override void CompleteContent()
        {
            Feed(chars, decoder.GetChars(Array.Empty<byte>(), 0, 0, chars, 0, true));
            if (line.Length > 0) { ProcessLine(line.ToString()); line.Clear(); }
            DispatchEvent();
        }

        void Feed(char[] buf, int count)
        {
            for (int i = 0; i < count; i++)
            {
                char c = buf[i];
                if (raw.Length < 16000) raw.Append(c);
                if (c == '\n') { ProcessLine(line.ToString()); line.Clear(); }
                else if (c != '\r') line.Append(c);
            }
        }

        void ProcessLine(string l)
        {
            if (l.Length == 0) { DispatchEvent(); return; }
            if (!l.StartsWith("data:")) return;
            string d = l.Substring(5);
            if (d.StartsWith(" ")) d = d.Substring(1);
            if (eventData.Length > 0) eventData.Append('\n');
            eventData.Append(d);
        }

        void DispatchEvent()
        {
            if (eventData.Length == 0) return;
            string json = eventData.ToString();
            eventData.Clear();
            if (json == "[DONE]") return;

            StreamResponse r;
            try { r = JsonUtility.FromJson<StreamResponse>(json); } catch { return; }
            if (r == null) return;

            if (r.error != null && !string.IsNullOrEmpty(r.error.message))
            {
                ApiError = $"{r.error.code} {r.error.status}: {r.error.message}";
                ApiErrorCode = r.error.code;
                return;
            }

            if (!string.IsNullOrEmpty(r.promptFeedback?.blockReason))
                BlockReason = r.promptFeedback.blockReason;

            if (r.candidates == null) return;

            foreach (Candidate c in r.candidates)
            {
                if (c == null) continue;
                if (!string.IsNullOrEmpty(c.finishReason)) FinishReason = c.finishReason;
                if (c.content?.parts == null) continue;

                foreach (Part p in c.content.parts)
                {
                    if (p == null || p.thought || string.IsNullOrEmpty(p.text)) continue;
                    text.Append(p.text);
                    try { onChunk?.Invoke(p.text); }
                    catch (Exception e) { CallbackError ??= e; }
                }
            }
        }
    }
}

// อยู่ใต้ LlmClient เพื่อให้ Unity ใช้ LlmClient เป็น MonoBehaviour หลักของไฟล์
[Serializable]
public class ChatMessage
{
    public string role;     // "user" หรือ "assistant"
    public string content;

    public ChatMessage(string role, string content)
    {
        this.role = role;
        this.content = content;
    }
}
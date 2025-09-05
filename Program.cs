using Microsoft.Extensions.Configuration;
using OpenAI;
using OpenAI.Chat;
using System.ClientModel;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;

namespace FunctionCallingAI
{
    partial class Program
    {
        private static readonly ChatTool getCurrentWeatherTool = ChatTool.CreateFunctionTool(
            functionName: nameof(GetCurrentWeather),
            functionDescription: "获取指定城市（中文拼音）的当前天气信息。请自动从用户问题中提取城市拼音作为 location 参数，例如用户问 北京，则提取为'beijing'，用户问西安，则提取为'xian'。",
            functionParameters: BinaryData.FromBytes("""
                {
                    "type": "object",
                    "properties": {
                        "location": {
                            "type": "string",
                            "description": "城市名称，必须为中文拼音。请自动从用户问题中提取城市拼音，例如 beijing、shanghai、xian。"
                        },
                        "unit": {
                            "type": "string",
                            "enum": [ "摄氏度", "华氏度" ],
                            "description": "温度单位，可选摄氏度或者华氏度。用户没有特别指定则使用摄氏度为单位。"
                        }
                    },
                    "required": [ "location" ]
                }
                """u8.ToArray())
        );

        private static readonly ChatTool getCurrentCityTool = ChatTool.CreateFunctionTool(
            functionName: nameof(GetCurrentCity),
            functionDescription: "获取当前用户的所在城市名称。无需用户输入城市，直接调用接口自动获取用户IP并解析出城市名。",
            functionParameters: BinaryData.FromBytes("""
                {
                    "type": "object",
                    "properties": {
                        "ip": {
                            "type": "string",
                            "description": "用户的公网IP地址。如果未提供，将自动获取用户当前的公网IP。"
                        }
                    },
                    "required": []
                }
                """u8.ToArray())
        );

        static async Task Main(string[] args)
        {
            IConfigurationRoot config = new ConfigurationBuilder().AddUserSecrets<Program>().Build();
            string? OpenAIkey = config["OpenAIKey"];
            string? OpenAIUrl = config["OpenAIurl"];
            string? DASHSCOPE_KEY = config["DashScopeKey"];
            string? DASHSCOPE_URL = config["DashScopeurl"];

            List<ChatMessage> messages =
                [
                    new UserChatMessage("今天天气怎么样？"),
                ];

            ChatCompletionOptions options = new()
            {
                Tools = {getCurrentWeatherTool, getCurrentCityTool },
            };


            ChatClient client = new(
                model: "qwen-plus",
                credential: new ApiKeyCredential(DASHSCOPE_KEY),
                options: new OpenAIClientOptions()
                {
                    Endpoint = new Uri(DASHSCOPE_URL)
                }
            );
            Console.WriteLine($"User >>> {messages[0].Content[0].Text}");

            bool requiresAction;

            do
            {
                requiresAction = false;
                ChatCompletion completion = client.CompleteChat(messages, options);

                switch (completion.FinishReason)
                {
                    case ChatFinishReason.Stop:
                        {
                            // Add the assistant message to the conversation history.
                            messages.Add(new AssistantChatMessage(completion));
                            break;
                        }

                    case ChatFinishReason.ToolCalls:
                        {
                            // First, add the assistant message with tool calls to the conversation history.
                            messages.Add(new AssistantChatMessage(completion));

                            // Then, add a new tool message for each tool call that is resolved.
                            foreach (ChatToolCall toolCall in completion.ToolCalls)
                            {
                                switch (toolCall.FunctionName)
                                {
                                    case nameof(GetCurrentCity):
                                        {
                                            string toolResult = await GetCurrentCity();
                                            messages.Add(new ToolChatMessage(toolCall.Id, toolResult));
                                            break;
                                        }

                                    case nameof(GetCurrentWeather):
                                        {
                                            // The arguments that the model wants to use to call the function are specified as a
                                            // stringified JSON object based on the schema defined in the tool definition. Note that
                                            // the model may hallucinate arguments too. Consequently, it is important to do the
                                            // appropriate parsing and validation before calling the function.
                                            using JsonDocument argumentsJson = JsonDocument.Parse(toolCall.FunctionArguments);
                                            bool hasLocation = argumentsJson.RootElement.TryGetProperty("location", out JsonElement location);
                                            bool hasUnit = argumentsJson.RootElement.TryGetProperty("unit", out JsonElement unit);

                                            if (!hasLocation)
                                            {
                                                throw new ArgumentNullException(nameof(location), "The location argument is required.");
                                            }

                                            string toolResult = hasUnit
                                                ? await GetCurrentWeather(location.GetString(), unit.GetString())
                                                : await GetCurrentWeather(location.GetString());
                                            messages.Add(new ToolChatMessage(toolCall.Id, toolResult));
                                            break;
                                        }

                                    default:
                                        {
                                            // Handle other unexpected calls.
                                            throw new NotImplementedException();
                                        }
                                }
                            }

                            requiresAction = true;
                            break;
                        }

                    case ChatFinishReason.Length:
                        throw new NotImplementedException("Incomplete model output due to MaxTokens parameter or token limit exceeded.");

                    case ChatFinishReason.ContentFilter:
                        throw new NotImplementedException("Omitted content due to a content filter flag.");

                    case ChatFinishReason.FunctionCall:
                        throw new NotImplementedException("Deprecated in favor of tool calls.");

                    default:
                        throw new NotImplementedException(completion.FinishReason.ToString());
                }
            } while (requiresAction);

            //ChatCompletion completion = client.CompleteChat("Say 'this is a test.'");

            Console.WriteLine($"ASSISTANT >>> {messages[^1].Content[0].Text}");
        }

        public static async Task<string> GetCurrentCity()
        {
            using var httpClient = new HttpClient();

            // 发送异步 GET 请求
            var response = await httpClient.GetStringAsync("http://ip-api.com/json/");

            // 解析 JSON
            using var doc = JsonDocument.Parse(response);
            var city = doc.RootElement.GetProperty("city").GetString();

            return city ?? "Unknown";
        }

        public static async Task<string> GetCurrentWeather(string location, string unit = "摄氏度")
        {
            // 你需要在和风天气官网申请一个免费的key
            string apihost = "mu3aapfdmf.re.qweatherapi.com";
            string defaultLocationID = "101010100"; // 默认北京市
            string jwt_token = "eyJhbGciOiJFZERTQSIsImtpZCI6IlQ3UFQ4TVBZTkUifQ.eyJzdWIiOiIyQzJFUUg4V05EIiwiaWF0IjoxNzU2NjI1ODg1LCJleHAiOjE3NTY2MzMwODV9.WYdml7108Hf1sbN7kVaGugYyiNZQg7Xdm0Rtf5eDvHzvmrmtEUeFmzaLH6fsxGWlPjRgJhoJ3tDlxJD5HpYhBA";

            using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt_token);
            httpClient.DefaultRequestHeaders.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));

            // 1. 获取城市 ID
            string geo_url = $"https://{apihost}/geo/v2/city/lookup?location={Uri.EscapeDataString(location)}";
            using var responseStream = await httpClient.GetStreamAsync(geo_url);
            using var decompressedStream = new GZipStream(responseStream, CompressionMode.Decompress);
            using var reader = new StreamReader(decompressedStream);
            string geoResponse = await reader.ReadToEndAsync();

            string location_ID = defaultLocationID;
            using (var geoDoc = JsonDocument.Parse(geoResponse))
            {
                if (geoDoc.RootElement.TryGetProperty("location", out var locations) && locations.GetArrayLength() > 0)
                {
                    location_ID = locations[0].GetProperty("id").GetString() ?? defaultLocationID;
                }
                else
                {
                    throw new Exception($"未找到匹配的城市：{location}");
                }
            }

            // 2. 获取天气信息
            string weather_url = $"https://{apihost}/v7/weather/now?location={location_ID}";
            using var responseWeather = await httpClient.GetStreamAsync(weather_url);
            using var decompressedWeather = new GZipStream(responseWeather, CompressionMode.Decompress);
            using var readerWeather = new StreamReader(decompressedWeather);
            string weatherResponse = await readerWeather.ReadToEndAsync();

            using var weatherDoc = JsonDocument.Parse(weatherResponse);
            var root = weatherDoc.RootElement;

            if (!root.TryGetProperty("code", out var code) || code.GetString() != "200")
            {
                throw new Exception("天气 API 返回异常");
            }

            var now = root.GetProperty("now");
            string temp = now.GetProperty("temp").GetString() ?? "未知";
            string feelsLike = now.GetProperty("feelsLike").GetString() ?? "未知";
            string text = now.GetProperty("text").GetString() ?? "未知";
            string windDir = now.GetProperty("windDir").GetString() ?? "未知";
            string windScale = now.GetProperty("windScale").GetString() ?? "未知";
            string humidity = now.GetProperty("humidity").GetString() ?? "未知";
            string precip = now.GetProperty("precip").GetString() ?? "未知";
            string pressure = now.GetProperty("pressure").GetString() ?? "未知";

            // 单位转换（和风天气默认摄氏度）
            if (unit.ToLower() == "fahrenheit" && double.TryParse(temp, out double c))
            {
                temp = ((c * 9 / 5) + 32).ToString("F1");
                feelsLike = (double.TryParse(feelsLike, out double f) ? ((f * 9 / 5) + 32).ToString("F1") : feelsLike);
            }
            return $"天气：{text}，气温：{temp}{unit}，体感温度：{feelsLike}{unit}，风向：{windDir}，风力：{windScale}级，湿度：{humidity}%，降水量：{precip}mm，气压：{pressure}hPa";
        }
    }
}
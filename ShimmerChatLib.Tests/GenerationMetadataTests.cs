using Newtonsoft.Json.Linq;
using SharperLLM.API;
using SharperLLM.FunctionCalling;
using SharperLLM.Util;
using ShimmerChatLib.Generation;

namespace ShimmerChatLib.Tests;

/// <summary>
/// 生成元数据字典：只记录服务端实际返回、且未被映射到消息既有字段的响应字段；
/// 克隆与流式累积必须保留它，不能共享可变 JSON 节点。
/// </summary>
public class GenerationMetadataTests
{
    [Fact]
    public void ChatMessageClone_DeepCopiesGenerationMetadata()
    {
        var original = new ChatMessage
        {
            Content = "x",
            GenerationMetadata = new Dictionary<string, object>
            {
                ["usage"] = JObject.Parse("""{"total_tokens":10}""")
            }
        };

        var clone = (ChatMessage)original.Clone();
        ((JObject)clone.GenerationMetadata!["usage"]!)["total_tokens"] = 99;

        ((JObject)original.GenerationMetadata!["usage"]!)["total_tokens"]!.Value<long>().Should().Be(10);
    }

    [Fact]
    public void OpenAIParseResponse_CapturesUnmappedFieldsAndSkipsConsumedFields()
    {
        var response = JObject.Parse("""
        {
          "id": "chatcmpl-1",
          "object": "chat.completion",
          "created": 123,
          "model": "gpt-x",
          "system_fingerprint": "fp",
          "service_tier": "default",
          "extra_top": "keep",
          "metadata": { "trace": "t1" },
          "usage": { "prompt_tokens": 1, "completion_tokens": 2, "total_tokens": 3 },
          "choices": [
            {
              "index": 0,
              "message": {
                "role": "assistant",
                "content": "hello",
                "reasoning_content": "because",
                "tool_calls": [
                  {
                    "id": "call_1",
                    "type": "function",
                    "function": { "name": "f", "arguments": "{}" }
                  }
                ],
                "refusal": null,
                "annotations": []
              },
              "logprobs": null,
              "finish_reason": "tool_calls"
            }
          ]
        }
        """);

        var result = OpenAIChatCompletionClient.ParseResponse(response);

        result.FinishReason.Should().Be(FinishReason.FunctionCall);
        result.Body.Content.Should().Be("hello");
        result.Body.thinking.Should().Be("because");
        result.Body.toolCalls.Should().ContainSingle();

        var metadata = result.Body.GenerationMetadata!;
        metadata.Should().ContainKeys(
            "id", "object", "created", "model", "system_fingerprint",
            "service_tier", "extra_top", "metadata", "usage", "choices");
        metadata.Should().NotContainKey("nonexistent");
        metadata["model"]!.ToString().Should().Be("gpt-x");
        ((JObject)metadata["usage"]!)["total_tokens"]!.Value<long>().Should().Be(3);
        ((JObject)metadata["metadata"]!)["trace"]!.ToString().Should().Be("t1");

        var choice = (JObject)((JArray)metadata["choices"]!)[0]!;
        choice.ContainsKey("finish_reason").Should().BeFalse();
        choice["index"]!.Value<int>().Should().Be(0);
        var message = (JObject)choice["message"]!;
        message.ContainsKey("content").Should().BeFalse();
        message.ContainsKey("reasoning_content").Should().BeFalse();
        message.ContainsKey("tool_calls").Should().BeFalse();
        message["role"]!.ToString().Should().Be("assistant");
        message.ContainsKey("refusal").Should().BeTrue();
        message.ContainsKey("annotations").Should().BeTrue();
    }

    [Fact]
    public void OpenAIParseResponse_OmitsFieldsNotReturned()
    {
        var response = JObject.Parse("""
        {
          "id": "only",
          "choices": [
            {
              "index": 0,
              "message": { "role": "assistant", "content": "hi" },
              "finish_reason": "stop"
            }
          ]
        }
        """);

        var result = OpenAIChatCompletionClient.ParseResponse(response);
        var metadata = result.Body.GenerationMetadata!;

        metadata.Should().ContainKey("id");
        metadata.Should().NotContainKeys(
            "object", "created", "model", "usage", "service_tier",
            "system_fingerprint", "metadata", "moderation");

        var choice = (JObject)((JArray)metadata["choices"]!)[0]!;
        choice.ContainsKey("finish_reason").Should().BeFalse();
        var message = (JObject)choice["message"]!;
        message["content"].Should().BeNull();
        message["role"]!.ToString().Should().Be("assistant");
    }

    [Fact]
    public void OpenAIParseStreamChunk_CapturesUnmappedFieldsAndSkipsConsumedFields()
    {
        var chunkJson = JObject.Parse("""
        {
          "id": "chatcmpl-chunk",
          "object": "chat.completion.chunk",
          "created": 456,
          "model": "m",
          "system_fingerprint": "fp",
          "choices": [
            {
              "index": 0,
              "delta": {
                "role": "assistant",
                "content": "hi",
                "reasoning_content": "why",
                "tool_calls": [
                  {
                    "index": 0,
                    "id": "call_1",
                    "function": { "name": "f", "arguments": "{}" }
                  }
                ]
              },
              "logprobs": null,
              "finish_reason": null
            }
          ]
        }
        """);

        var chunk = OpenAIChatCompletionClient.ParseStreamChunk(chunkJson);

        chunk.Body.Content.Should().Be("hi");
        chunk.Body.thinking.Should().Be("why");
        chunk.Body.toolCalls.Should().ContainSingle();
        chunk.Body.GenerationMetadata.Should().NotBeNull();

        var metadata = chunk.Body.GenerationMetadata!;
        metadata.Should().ContainKeys("id", "object", "created", "model", "system_fingerprint", "choices");
        var choice = (JObject)((JArray)metadata["choices"]!)[0]!;
        choice.ContainsKey("finish_reason").Should().BeFalse();
        var delta = (JObject)choice["delta"]!;
        delta.ContainsKey("content").Should().BeFalse();
        delta.ContainsKey("reasoning_content").Should().BeFalse();
        delta.ContainsKey("tool_calls").Should().BeFalse();
        delta["role"]!.ToString().Should().Be("assistant");
    }

    [Fact]
    public void ResponseExMerge_CombinesGenerationMetadata_NextWins()
    {
        var prev = new ResponseEx
        {
            Body = new ChatMessage
            {
                Content = "a",
                GenerationMetadata = new Dictionary<string, object>
                {
                    ["id"] = JValue.CreateString("c1"),
                    ["usage"] = JObject.Parse("""{"total_tokens":1}""")
                }
            },
            FinishReason = FinishReason.None
        };
        var next = new ResponseEx
        {
            Body = new ChatMessage
            {
                Content = "b",
                GenerationMetadata = new Dictionary<string, object>
                {
                    ["id"] = JValue.CreateString("c1"),
                    ["system_fingerprint"] = JValue.CreateString("fp"),
                    ["usage"] = JObject.Parse("""{"total_tokens":2}""")
                }
            },
            FinishReason = FinishReason.Stop
        };

        var combined = prev + next;

        combined.Body.GenerationMetadata.Should().ContainKeys("id", "system_fingerprint", "usage");
        combined.Body.GenerationMetadata!["system_fingerprint"]!.ToString().Should().Be("fp");
        ((JObject)combined.Body.GenerationMetadata["usage"]!)["total_tokens"]!.Value<long>().Should().Be(2);
    }

    [Fact]
    public async Task ToolCallLoop_Accumulate_MergesGenerationMetadataFromChunks()
    {
        var api = new ConfigurableChatClient();
        api.AddStreamChunks(
            new ResponseEx
            {
                Body = new ChatMessage
                {
                    Content = "Hel",
                    GenerationMetadata = new Dictionary<string, object>
                    {
                        ["id"] = JValue.CreateString("c1"),
                        ["usage"] = JObject.Parse("""{"total_tokens":1}""")
                    }
                },
                FinishReason = FinishReason.None
            },
            new ResponseEx
            {
                Body = new ChatMessage
                {
                    Content = "lo",
                    GenerationMetadata = new Dictionary<string, object>
                    {
                        ["id"] = JValue.CreateString("c1"),
                        ["system_fingerprint"] = JValue.CreateString("fp"),
                        ["usage"] = JObject.Parse("""{"total_tokens":2}""")
                    }
                },
                FinishReason = FinishReason.Stop
            });

        ResponseEx? final = null;
        var host = new StubToolCallLoopHost(onComplete: (rsp, ct) =>
        {
            final = rsp;
            return Task.FromResult(false);
        });

        await new ToolCallLoop().RunAsync(api, Array.Empty<Tool>(), host);

        final.Should().NotBeNull();
        final!.Body.Content.Should().Be("Hello");
        final.Body.GenerationMetadata.Should().ContainKeys("id", "system_fingerprint", "usage");
        ((JObject)final.Body.GenerationMetadata!["usage"]!)["total_tokens"]!.Value<long>().Should().Be(2);
    }
}

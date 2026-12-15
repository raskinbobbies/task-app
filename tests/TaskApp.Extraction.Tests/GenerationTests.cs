namespace TaskApp.Extraction.Tests;

public class GenerationTests
{
    private const int End = 0;

    [Theory]
    [InlineData(2, false)] // ends before the cap
    [InlineData(3, false)] // exactly the cap, and complete
    [InlineData(4, true)] // one more to write
    public async Task The_cap_is_hit_only_when_the_model_had_more_to_write(int answerTokens, bool hitCap)
    {
        var tokens = new Queue<int>([.. Enumerable.Range(1, answerTokens), End]);
        var taken = new List<int>();

        var cut = await GenerationLoop.RunAsync(3, tokens.Dequeue, t => t == End, t => { taken.Add(t); return Task.CompletedTask; });

        Assert.Equal(hitCap, cut);
        Assert.Equal(Enumerable.Range(1, Math.Min(answerTokens, 3)), taken);
    }

    [Fact]
    public void The_offloaded_layer_count_is_read_from_llama_cpps_log_and_forgotten_at_the_next_load()
    {
        LlamaBackend.ReadNativeLog("load_tensors: offloaded 37/37 layers to GPU\n");
        LlamaBackend.ReadNativeLog("load_tensors: loading model tensors");
        Assert.Equal("37/37", LlamaBackend.OffloadedLayers);

        LlamaBackend.BeginModelLoad();
        Assert.Null(LlamaBackend.OffloadedLayers);
    }

    [Fact]
    public void The_load_line_names_the_backend_layers_and_time()
    {
        Assert.Equal("Model loaded: backend Vulkan (GPU offload), GPU layers offloaded 37/37, load time 3.2 s",
            LlamaBackend.LoadedLine(new("Vulkan", "Vulkan (GPU offload)"), "37/37", TimeSpan.FromSeconds(3.21)));
        Assert.Equal("Model loaded: backend CPU (AVX2), GPU layers offloaded 0, load time 5.0 s",
            LlamaBackend.LoadedLine(new("CPU", "CPU (AVX2)"), null, TimeSpan.FromSeconds(5)));
        Assert.Equal("Model loaded: file model-q4.gguf, backend CPU (AVX2), GPU layers offloaded 0, load time 5.0 s",
            LlamaBackend.LoadedLine(new("CPU", "CPU (AVX2)"), null, TimeSpan.FromSeconds(5), "model-q4.gguf"));
    }
}

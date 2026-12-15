using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace TaskApp.Extraction.Tests;

/// <summary>The S1b freeze (docs/DRAFT-REPLY.md, "Freeze record"): every file that changes what a draft is, how it is
/// checked or what the reader and the counts see, pinned by SHA-256 of its LF bytes. A change to any of them fails here;
/// it needs a new owner decision and restarts S1b's dev runs and reader before S3 (and voids S2 once S2 has started).
/// These hashes are the one place the freeze is recorded; S3 copies them into its run report.</summary>
public class DraftFreezeTests
{
    public static readonly IReadOnlyDictionary<string, string> Frozen = new Dictionary<string, string>
    {
        ["src/TaskApp.Extraction/DraftReplyPrompt.cs"] = "13f829e7d09bdf55d919a8963706ca780cd490a660532aad0d0954e61f283288",
        ["src/TaskApp.Extraction/DraftReplyCheck.cs"] = "e7ded70fa5cfa23d4789d9488f4cd59f145be7751c768352d792a56c42eb6ee4",
        ["src/TaskApp.Extraction/DraftReplyCheck.Times.cs"] = "643f4fe8edc93db4bbb5b681a8f1d10806ed561f0e3454083abf5289e24400aa",
        ["src/TaskApp.Extraction/DraftGuard.cs"] = "01e31a50e26a193639b2aee4005825b4a374af9caba3d74bec79fb40050a6bc9",
        ["src/TaskApp.Extraction/DraftStance.cs"] = "0df588cc3da0f52a36019d70cf73334a02abf4914d37ac7eebd124bd3c86e891",
        ["src/TaskApp.Extraction/DraftSensitiveText.cs"] = "49ffa1bbe44b1249498b055444643c4466a4763bfe38c9a5fab2ec5eefb84570",
        ["src/TaskApp.Extraction/ExtractionPrompt.cs"] = "8447c8120ccc9cffced9168ae798b17b663d6ba5f86a64509aa65738879976f4",
        ["src/TaskApp.Extraction/LlamaTextGenerator.cs"] = "3b4d7ad53d83aec931afb7185699fb3c20d9d1e31b74a6e554f1ee24adeb7bdf",
        ["src/TaskApp.Extraction/ExtractorOptions.cs"] = "00fc33a4c1ead3d79af79cb6395ef9f688c1fcb222987d6c59be29388a049d4e",
        ["src/TaskApp.Extraction/ModelCatalog.cs"] = "9d382cba844524746fecd2c8663c4dd97a72771439ca289b557a568758351f53",
        ["tools/ExtractionBench/DraftReply/DraftBench.cs"] = "c282e98004a33e6ff6cd1a991b85c510d9206a9eca4ebc6a532be8a194273c5d",
        ["tests/TaskApp.Extraction.Tests/DraftEval.cs"] = "96e861c99b2a082aba671a4c0518279a205135200554d5ed63d59cefd140c369",
    };

    /// <summary>The LLamaSharp package (and with it llama.cpp) the dev runs used.</summary>
    public const string LlamaSharpVersion = "0.27.0";

    [Fact]
    public void Every_frozen_file_is_byte_identical_to_the_freeze()
    {
        var root = RepoRoot();
        var changed = Frozen
            .Where(f => Sha256(Path.Combine(root, f.Key)) != f.Value)
            .Select(f => $"{f.Key}: {Sha256(Path.Combine(root, f.Key))}")
            .ToList();
        Assert.Empty(changed);
    }

    [Fact]
    public void The_llamasharp_version_and_model_pin_are_the_frozen_ones()
    {
        var csproj = File.ReadAllText(Path.Combine(RepoRoot(), "src/TaskApp.Extraction/TaskApp.Extraction.csproj"));
        Assert.Matches(new Regex($"Include=\"LLamaSharp\" Version=\"{Regex.Escape(LlamaSharpVersion)}\""), csproj);
        Assert.Equal("3605803b982cb64aead44f6c1b2ae36e3acdb41d8e46c8a94c6533bc4c67e597", ModelCatalog.Default.Sha256.ToLowerInvariant());
    }

    private static string Sha256(string path) =>
        File.Exists(path) ? Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))) : "missing";

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "TaskApp.sln")))
                return dir.FullName;
        throw new InvalidOperationException("TaskApp.sln not found above " + AppContext.BaseDirectory);
    }
}

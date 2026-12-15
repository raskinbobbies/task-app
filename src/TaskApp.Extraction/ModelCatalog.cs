namespace TaskApp.Extraction;

/// <summary>A downloadable GGUF model pinned to an exact file (commit-pinned URL plus SHA-256).</summary>
public sealed record ModelSpec(string Id, string FileName, Uri Url, string Sha256, long SizeBytes, string Licence);

/// <summary>
/// Candidate models from docs/EXTRACTION.md section 3. Only <see cref="Default"/> has been benchmarked so far; the others
/// are pinned so they can be benchmarked and offered later. Only permissively licensed models belong here.
/// </summary>
public static class ModelCatalog
{
    public static readonly ModelSpec Qwen3_4B_Instruct = new(
        "qwen3-4b-instruct-2507-q4km",
        "Qwen3-4B-Instruct-2507-Q4_K_M.gguf",
        new Uri("https://huggingface.co/unsloth/Qwen3-4B-Instruct-2507-GGUF/resolve/a06e946bb6b655725eafa393f4a9745d460374c9/Qwen3-4B-Instruct-2507-Q4_K_M.gguf"),
        "3605803b982cb64aead44f6c1b2ae36e3acdb41d8e46c8a94c6533bc4c67e597",
        2_497_281_120,
        "Apache-2.0");

    public static readonly ModelSpec Phi4_Mini_Instruct = new(
        "phi-4-mini-instruct-q4km",
        "microsoft_Phi-4-mini-instruct-Q4_K_M.gguf",
        new Uri("https://huggingface.co/bartowski/microsoft_Phi-4-mini-instruct-GGUF/resolve/7ff82c2aaa4dde30121698a973765f39be5288c0/microsoft_Phi-4-mini-instruct-Q4_K_M.gguf"),
        "01999f17c39cc3074afae5e9c539bc82d45f2dd7faa3917c66cbef76fce8c0c2",
        2_491_874_688,
        "MIT");

    public static readonly ModelSpec Qwen3_1_7B = new(
        "qwen3-1.7b-q4km",
        "Qwen3-1.7B-Q4_K_M.gguf",
        new Uri("https://huggingface.co/unsloth/Qwen3-1.7B-GGUF/resolve/d7f544eead698dbd1f15126ef60b45a1e1933222/Qwen3-1.7B-Q4_K_M.gguf"),
        "b139949c5bd74937ad8ed8c8cf3d9ffb1e99c866c823204dc42c0d91fa181897",
        1_107_409_472,
        "Apache-2.0");

    /// <summary>The model the app downloads unless the owner picks another. See docs/EXTRACTION.md for why.</summary>
    public static ModelSpec Default => Qwen3_4B_Instruct;

    public static IReadOnlyList<ModelSpec> All { get; } = [Qwen3_4B_Instruct, Phi4_Mini_Instruct, Qwen3_1_7B];

    public static ModelSpec? Find(string id) => All.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
}

# The model file

Task runs a local GGUF model inside the app. It is downloaded once, and only when the owner asks. The app's other
network use is the update check against GitHub Releases (below) and downloading an update the owner chooses to
install. Work data is never sent anywhere.

## The file

| | Default model |
|---|---|
| Model | Qwen3-4B-Instruct-2507, Q4_K_M (Apache-2.0) |
| Size | 2,497,281,120 bytes (2.5 GB) |
| SHA-256 | `3605803b982cb64aead44f6c1b2ae36e3acdb41d8e46c8a94c6533bc4c67e597` |
| Download URL | `https://huggingface.co/unsloth/Qwen3-4B-Instruct-2507-GGUF/resolve/a06e946bb6b655725eafa393f4a9745d460374c9/Qwen3-4B-Instruct-2507-Q4_K_M.gguf` |
| Installed as | `%LOCALAPPDATA%\Task\models\Qwen3-4B-Instruct-2507-Q4_K_M.3605803b982c.gguf` |

The URL is pinned to a commit, so the file can't change under us. The other catalog models (not the default, not yet
benchmarked) are in `src/TaskApp.Extraction/ModelCatalog.cs` with their own URL, size and hash.

Next to the model the app keeps `<file>.verified` (size, timestamp and hash, so it isn't re-hashed on every start).
While a download runs it also keeps `<file>.part` and `<file>.part.meta`. Free space needed: the file plus 256 MB.

## Hosts for the IT allowlist

HTTPS (443) only, outbound, GET requests:

| Host | Why |
|---|---|
| `huggingface.co` | The download URL. It answers with a redirect to the CDN. |
| `*.hf.co` | Hugging Face's CDN, which serves the file. On 2026-12-10 the redirect went to `us.aws.cdn.hf.co`; the host depends on region and can change (older files use `cdn-lfs*.hf.co`, `cas-bridge.xethub.hf.co`), so allow the wildcard. |
| `api.github.com` | Update check: shortly after start and every 4 hours. Turn it off in **Settings → Updates & Setup**. |
| `github.com` | Update download, only when the owner installs an update. |
| `objects.githubusercontent.com`, `release-assets.githubusercontent.com` | Where GitHub redirects the update download. |

The app uses the Windows system proxy (the same settings as Edge, including PAC files and auto-detect). If the proxy
asks for a login, it answers with the signed-in Windows account; those credentials go to the proxy only, not to
Hugging Face. A proxy that inspects TLS works if its root certificate is in the Windows certificate store. The
download resumes after an interruption and stops with a "try again" message if no data arrives for 60 seconds.

## If the download is blocked: download elsewhere and import

1. On any machine with internet access, open the download URL above in a browser and save the file.
2. Check the hash before you copy it. It must equal the SHA-256 above.
   - Windows (PowerShell): `Get-FileHash .\Qwen3-4B-Instruct-2507-Q4_K_M.gguf -Algorithm SHA256`
   - macOS / Linux: `shasum -a 256 Qwen3-4B-Instruct-2507-Q4_K_M.gguf`
3. Copy the file to the work laptop (USB drive or a company file share).
4. Import it with **Import model from file** in the app (`ModelInstaller.ImportAsync`). The app copies it into the
   models folder, checks the size and SHA-256 again, and refuses a damaged or different file with a message that
   shows the expected and actual hash. The original file is left where it was.

Without the app's import, copying the file into `%LOCALAPPDATA%\Task\models\` under the "Installed as" name also
works: the app hashes it on first start and never goes online.

## Memory

The model file is memory-mapped (llama.cpp's default): mapped pages are shared, the OS can drop them under pressure,
and Task Manager's "Memory" column (private working set) doesn't count them. After 5 minutes with no model call
(`ExtractorOptions.UnloadAfterIdle`) Task frees the model and its context, and the `usage:` line says
`model not loaded`. The next mail loads it again (about 2 s on the CPU backend, 1.5 s on Vulkan). `app.log` gets
`model: unloaded (idle N min)`, and on each reload the `Model loaded: …` line (backend, offloaded layers) plus
`model: loaded in N s`. A reload that fails holds the mail queue ("waiting for the model", growing backoff) instead
of failing messages. The speech model is freed the same way 2 minutes after its last transcription.

## Speech model

Spoken capture (meeting-end prompt, quick capture) runs whisper.cpp inside the app through Whisper.net
(`src/TaskApp.Speech`). It uses the CPU runtime only. Windows online speech services are not used. Audio stays in
memory and is cleared after transcription. It is never written to disk and never sent anywhere.

| | Speech model |
|---|---|
| Model | Whisper small, English-only (`ggml-small.en.bin`, MIT) |
| Size | 487,614,201 bytes (488 MB) |
| SHA-256 | `c6138d6d58ecc8322097e0f987c32f1be8bb0a18532a3f88f734d1bbf9c41e5d` |
| Download URL | `https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-small.en.bin` |
| Installed as | `%LOCALAPPDATA%\Task\models\ggml-small.en.c6138d6d58ec.bin` |

It installs with the same `ModelInstaller` as the extraction model (`SpeechModelCatalog.Default`): same hosts for
the IT allowlist, same system proxy, resume and **Import model from file**. Check the hash with
`Get-FileHash .\ggml-small.en.bin -Algorithm SHA256`. Whisper.net needs the Microsoft Visual C++ 2015–2022 x64
runtime, which the app reports by name if it's missing.

Small.en was chosen because it gives good English accuracy at a few seconds' latency per short clip on a laptop
CPU. Base (148 MB) is faster but makes more mistakes. To run the real-model test on a Mac, set
`TASK_SPEECH_MODEL_PATH` to the file and optionally `TASK_SPEECH_SAMPLE_WAV` to a WAV file containing speech.

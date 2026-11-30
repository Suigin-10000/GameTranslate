# 第三者のモデルとライブラリ

リポジトリの MIT ライセンスはゲーム翻訳の自作コードに適用されます。モデルと初回セットアップで取得するライブラリには、各配布元の条件が適用されます。

## Windows版に入っているモデル

| データ | ライセンスと入手元 |
| --- | --- |
| `data/ai/Hy-MT2-1.8B-Q4_K_M.gguf` | Tencentの公式GGUF。Copyright (C) 2026 Tencent. Apache 2.0。本文は `data/ai/LICENSE-Hy-MT2.txt`。SHA-256 `dc5f44fcf1fa496ee7ad725982c0c8c553a4de00259b53af84c4b89fb0c06699`。[公式ファイル](https://huggingface.co/tencent/Hy-MT2-1.8B-GGUF/blob/main/Hy-MT2-1.8B-Q4_K_M.gguf) |
| `data/model/` | Argos Open Techが英日モデル `en_ja-1_1` の学習・パッケージ化分を CC0 と表明しています。使用するモデル、語彙、トークナイザーを公式パッケージから変更せず抜き出し、元の出典表記を `data/model/README.md` に収録しています。Stanzaのファイルは同梱していません。[モデル別ライセンス](https://community.libretranslate.com/t/model-licenses-for-argos-translate/2442) · [公式のモデル一覧](https://github.com/argosopentech/argospm-index) · [CC0](https://creativecommons.org/publicdomain/zero/1.0/) |
| `data/ocr/` | RapidAIが配布するPP-OCRのONNXモデル3本。登録表のSHA-256と一致。Apache 2.0。権利者と変換の出典は、同梱の `data/ocr/MODEL_LICENSES.md` を参照してください。ライセンス本文は `data/ocr/LICENSE-Apache-2.0.txt`。[公式登録表](https://github.com/RapidAI/RapidOCR/blob/main/python/rapidocr/default_models.yaml) · [公式の帰属・再配布通知](https://github.com/RapidAI/RapidOCR/blob/main/python/MODEL_LICENSES.md) |

| RapidOCRモデル | SHA-256 |
| --- | --- |
| `ch_PP-OCRv4_det_infer.onnx` | `d2a7720d45a54257208b1e13e36a8479894cb74155a5efe29462512d42f49da9` |
| `ch_PP-OCRv4_rec_infer.onnx` | `48fc40f24f6d2a207a2b1091d3437eb3cc3eb6b676dc3ef9c37384005483683b` |
| `ch_ppocr_mobile_v2.0_cls_infer.onnx` | `e47acedf663230f8863ff1ab0e64dd2d82b838fceb5957146dab185a89d6215c` |

Windows版のネイティブ実行ファイルには Zig 0.14.1 と MinGW-w64 のビルド時のランタイムコードが含まれます。ライセンスは `notices/` に収録しています。[Zigのライセンス](https://github.com/ziglang/zig/blob/0.14.1/LICENSE) · [同バージョンのMinGW-w64ライセンス](https://github.com/ziglang/zig/blob/0.14.1/lib/libc/mingw/COPYING)

## 利用者のPCにセットアップするもの

- **Python** は対応する既存の64ビット版を使います。見つからない場合は、Python Software Foundationの公式配布パッケージをNuGetから取得し、SHA-256を確認してアプリ内に展開します。[Python公式のNuGet説明](https://docs.python.org/3.12/using/windows.html#the-nuget-org-packages) · [配布パッケージ](https://www.nuget.org/packages/python/3.12.10)
- **Visual C++ ランタイム** が必要な場合はMicrosoftの公式ページから入手します。[Microsoft](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist)
- **Python パッケージ** は `requirements.txt` に従い、PyPIから直接取得します。具体的なバージョンと条件は、各配布物のライセンスを参照してください。[CTranslate2](https://pypi.org/project/ctranslate2/4.8.1/) · [Shapely](https://pypi.org/project/shapely/2.1.2/) · [RapidOCR](https://pypi.org/project/rapidocr-onnxruntime/1.4.4/)
- **llama.cpp / ggml** は公式Windows x64 Vulkan版 b12758 から取得します。MITライセンス。実行ライブラリが使う LLVM OpenMP のライセンスと通知は公式アーカイブから一緒に取り出します。[公式リリース](https://github.com/ggml-org/llama.cpp/releases/tag/b12758) · [llama.cppのライセンス](https://github.com/ggml-org/llama.cpp/blob/b12758/LICENSE)

セットアップ後の `data/.venv` と `data/ai` の実行ライブラリを含むフォルダを再梱包する場合は、その配布物に対して各依存ライブラリの再配布条件を確認してください。

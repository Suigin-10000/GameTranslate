# ゲーム翻訳

ゲーム画面の英語を自動で読み取り、日本語に翻訳するWindowsアプリです。翻訳はPC内で行います。

## リリース

最新テスト版は **v0.1.1** です。

- **[Windows版ZIPをダウンロード](https://github.com/Suigin-10000/GameTranslate/releases/download/v0.1.1/GameTranslate-GitHub-Windows-x64-v0.1.1.zip)**
- [v0.1.1のリリースページ](https://github.com/Suigin-10000/GameTranslate/releases/tag/v0.1.1)で変更内容を確認
- [過去のリリース一覧](https://github.com/Suigin-10000/GameTranslate/releases)

ダウンロード後は、ZIPを展開して初回だけ `Setup.cmd` を実行します。[画像付きの使い方](docs/USER-GUIDE.md)

![ゲーム翻訳の操作例。ゲーム画面の英語を右側のパネルに日本語で表示。](docs/images/translation-panel.png)

## Windows版の使い方

1. **Releases** から、**Assets** にある名前が `GameTranslate-GitHub-Windows-x64` で始まるZIPをダウンロードして、すべて展開します。`Code → Download ZIP` や `Source code (zip)` はソースコードを取得するリンクです。
2. 64ビット版のPython 3.10、3.11、3.12のいずれかを用意します。Visual C++ランタイムが未導入なら、Microsoftのx64版も入れます。[Python公式](https://www.python.org/downloads/windows/) · [Microsoft公式](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist)
3. インターネットにつないで `Setup.cmd` を実行し、`Setup complete` と表示されるまで待ちます。
4. `ゲーム翻訳.exe` を起動し、左側の **＋** からゲームを登録します。初回のゲーム一覧は空です。

セットアップ完了後の翻訳にインターネット接続やAPIキーは不要です。ゲーム登録や表示設定、困ったときの手順は、画像付きの説明書を参照してください。[使い方の説明書](docs/USER-GUIDE.md) · [モデルの出典とライセンス](THIRD-PARTY.md)

## ソースからビルド

Windows x64で、.NET Framework 4.8、Zig 0.14.1、64ビット版 Python 3.10〜3.12、llama.cpp b12758のソースを用意します。[Zigの入手先](https://ziglang.org/download/) · [llama.cpp b12758](https://github.com/ggml-org/llama.cpp/releases/tag/b12758)

```powershell
.\Build.ps1 -LlamaSource C:\path\to\llama.cpp-b12758
python Get-Models.py build/data
.\build\Setup.cmd
```

`Build.ps1` の `-Zig` で `zig.exe` のパスを指定できます。`Get-Models.py` は公式配布元からモデルを取得してSHA-256を確認します。ビルドと初回セットアップが完了したら、`build` フォルダーの `ゲーム翻訳.exe` を起動します。

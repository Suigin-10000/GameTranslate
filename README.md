# ゲーム翻訳

ゲーム画面の英語を自動で読み取り、日本語に翻訳するWindowsアプリです。翻訳はPC内で行います。

## Windows版の使い方

1. ZIPを展開し、書き込みできるフォルダーに置きます。
2. 64ビット版 Python 3.10、3.11、3.12 のいずれかをインストールします。未導入の場合は、Microsoftの Visual C++ v14 再頒布可能パッケージ（x64）も入れます。[Python公式](https://www.python.org/downloads/windows/) · [Microsoft公式](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist)
3. インターネットに接続して `Setup.cmd` を実行します。最初の1回だけ、PyPIとllama.cppのGitHub Releasesから実行ライブラリを取得します。翻訳・OCRモデルはWindows版ZIPに入っています。
4. `ゲーム翻訳.exe` を起動し、「＋」からゲームを登録します。訳文の表示先は「画面」と「パネル」から選べます。

セットアップ完了後の翻訳にインターネット接続やAPIキーは不要です。モデルの出典とライセンスは [THIRD-PARTY.md](THIRD-PARTY.md) を参照してください。

## ソースからビルド

Windows x64で、.NET Framework 4.8、Zig 0.14.1、64ビット版 Python 3.10〜3.12、llama.cpp b12758のソースを用意します。[Zigの入手先](https://ziglang.org/download/) · [llama.cpp b12758](https://github.com/ggml-org/llama.cpp/releases/tag/b12758)

```powershell
.\Build.ps1 -LlamaSource C:\path\to\llama.cpp-b12758
python Get-Models.py build/data
.\build\Setup.cmd
```

`Build.ps1` の `-Zig` で `zig.exe` のパスを指定できます。`Get-Models.py` は公式配布元からモデルを取得してSHA-256を確認します。ビルドと初回セットアップが完了したら、`build` フォルダーの `ゲーム翻訳.exe` を起動します。

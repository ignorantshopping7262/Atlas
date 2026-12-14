
# Atlas

On Windows 10 or 11 (x64), choose **Code → Download ZIP** on the repository's `main` branch, extract the entire ZIP and double-click **`Atlas.cmd`**. Keep the `portable` folder next to it.

The ZIP includes .NET 10. Atlas needs internet access for public searches. Embedded Google results use the [Microsoft Edge WebView2 Evergreen Runtime](https://developer.microsoft.com/microsoft-edge/webview2/). If it is unavailable, Atlas offers to open Google in your default browser. History and preferences are stored locally under `%LOCALAPPDATA%\Atlas`.

Maintainers can run `dotnet publish Atlas/Atlas.csproj -c Release -r win-x64 --self-contained true -p:AtlasPortable=true -o artifacts/portable` with the SDK in `global.json`. Use an empty output folder, replace `portable` with the new publish output, and commit it with the app or runtime changes.

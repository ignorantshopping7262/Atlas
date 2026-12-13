# Atlas

Check your own public accounts by username or email on Windows. Download **Atlas-Windows-x64.zip** from Releases, extract it, and double-click **Atlas.exe**.

Verified results match a site rule, show the searched username, and return a different result for a random control username. Verification describes the page response and does not establish account ownership. Uncertain results need manual review. Searches contact the listed sites directly. An email lookup checks its local part as a possible username and uses the SHA-256 email hash for Gravatar. Optional history and settings are stored under the Windows user profile. The Export button saves the displayed results.

Build with the .NET 8 SDK on Windows using `./build.ps1`. Run the controlled account checks with `dotnet run --project Atlas.Checks -c Release`. Add `-- --desktop` to validate progress animation, resizing, filters, and cancellation inside WPF on a Windows desktop.

Atlas includes the supplied catalog and site signatures derived from [WhatsMyName](https://github.com/WebBreacher/WhatsMyName), © Micah Hoffman and contributors, under [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/). Atlas removes credential-like headers and replaces the keyed Disqus endpoint with its public profile URL. Catalog rows without signatures require manual review.

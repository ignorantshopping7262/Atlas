# Atlas

Check your own public accounts by username or email on Windows. Download **Atlas-Windows-x64.zip** from Releases, extract it, and double-click **Atlas.exe**.

Verified results match a site rule, show the searched username, and return a different result for a random control username. Verification describes the page response and does not establish account ownership. Account searches contact the listed sites directly, including labeled adult sites. An email lookup checks its local part as a possible username and uses the SHA-256 email hash for Gravatar. Web Mentions and Documents open unverified public results in the default browser. Optional account search history is stored under the Windows user profile. The Export button saves displayed account results.

Build with the .NET 8 SDK on Windows using `./build.ps1`. Run the controlled account checks with `dotnet run --project Atlas.Checks -c Release`. Add `-- --desktop` to validate progress animation, resizing, filters, and cancellation inside WPF on a Windows desktop.

Atlas includes the supplied catalog and site signatures derived from [WhatsMyName](https://github.com/WebBreacher/WhatsMyName), © Micah Hoffman and contributors, under [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/). Atlas removes credential-like headers and replaces the keyed Disqus endpoint with its public profile URL. Catalog rows without signatures require manual review.

# Publish creator files from a self-hosted DeskSync server

DeskSync keeps the source archive in its encrypted share. Publishing makes a separate copy on a Windows IIS server. Anyone with the resulting HTTPS URL can open that copy. A private GitHub repository can list those URLs alongside its private DeskSync references.

## Request links from Windows

1. Sync the files you want to share. Choose the actual creator files, including a JPG or PNG poster if you want a video thumbnail.
2. In DeskSync, open **Settings → Creator publishing → Export publishing request**. Select the files and save the JSON request. The request uses paths relative to the DeskSync folder and SHA-256 hashes of the exact versions you selected.
3. Send the request to your server operator through your normal channel. The operator verifies which account submitted it. Exporting a request creates a local JSON file.

An agent can make the same request on a machine with the originals. Use forward slashes in the relative paths and get the digests with PowerShell's Get-FileHash.

~~~json
{
  "files": [
    {
      "path": "Episode 55/Screenplay.fdx",
      "sha256": "<64 hexadecimal characters from Get-FileHash>"
    }
  ]
}
~~~

## Set up account directories and IIS

Provision a separate synced folder and a separate public folder for each account. Use a distinct HTTPS directory URL for each public folder. Accounts and their devices should have access only to their own sync share. Keep the publisher configuration and scripts in an operator-controlled directory outside all shares and web roots.

Copy [creator-media.web.config](../scripts/creator-media.web.config) into each public folder as web.config. Bind that folder to its HTTPS URL in IIS. Give the app pool identity read access to web.config, the anonymous IIS identity read access to the content, and the publisher account write access. Allow only the static file handler for this route, using IIS Manager or applicationHost.config if handler settings are locked. The template disables browsing and accepts GET or HEAD for supported media and creator document extensions. Final Draft files use application/octet-stream. Verify the HTTPS binding, a test download, and a byte-range response for MP4 before using the route. See [IIS request filtering](https://learn.microsoft.com/en-us/iis/configuration/system.webserver/security/requestfiltering/fileextensions/) and [MIME maps](https://learn.microsoft.com/en-us/iis/configuration/system.webserver/staticcontent/mimemap).

Example operator configuration:

~~~json
{
  "minimumFreeBytes": 2147483648,
  "accounts": {
    "studio-a": {
      "syncRoot": "D:/DeskSync/studio-a",
      "publicRoot": "D:/CreatorMedia/studio-a",
      "publicBaseUrl": "https://media.example.com/creator/studio-a",
      "storageLimitBytes": 10737418240
    },
    "studio-b": {
      "syncRoot": "D:/DeskSync/studio-b",
      "publicRoot": "D:/CreatorMedia/studio-b",
      "publicBaseUrl": "https://media.example.com/creator/studio-b",
      "storageLimitBytes": 5368709120
    }
  }
}
~~~

The account limit counts synced files and public copies. The publisher checks it before publishing and holds a lock across accounts that use the same configuration file. This limit governs publishing. Apply any independent sync or filesystem quota through the storage provider. The DeskSync disk meter reports physical capacity.

## Publish and verify

Run [Publish-DesksyncMedia.ps1](../scripts/Publish-DesksyncMedia.ps1) on the Windows IIS host with PowerShell 7.2 or later. The operator chooses the account from verified context. The request specifies files and checksums only.

~~~powershell
$config = 'C:\ProgramData\DesksyncPublisher\accounts.json'
.\scripts\Publish-DesksyncMedia.ps1 -ConfigPath $config -Account studio-a

$request = 'C:\ProgramData\DesksyncPublisher\requests\episode-55.json'
$result = .\scripts\Publish-DesksyncMedia.ps1 -ConfigPath $config -Account studio-a -RequestPath $request
$result.files | Format-Table path, url, sha256
~~~

The first command reports usage and available bytes. The second creates a public copy after matching the synced bytes to the request. Identical repeats reuse the existing URL. A new version has a new URL. To retire an old URL, an operator can take its public copy offline and purge any CDN cache. The source stays in DeskSync. Later sync arrivals stay private until approved.

Check a public video with a GET request for an initial byte range. Expect 206 Partial Content, video/mp4 and a matching Content-Range. For a screenplay verify its download and checksum. Check the poster URL before using it in GitHub.

## Add the links to GitHub

Keep the full media collection in DeskSync. In the repository, list each asset's DeskSync-relative path and verified HTTPS URL. Use an ordinary link for downloads. For a video, link its poster image to the MP4 or to your IIS watch page.

~~~markdown
[Download the Final Draft screenplay](https://media.example.com/creator/studio-a/episode-55-example.fdx)

[![Episode 55 animatic](https://media.example.com/creator/studio-a/episode-55-example.jpg)](https://media.example.com/creator/studio-a/episode-55-example.mp4)
~~~

For inline playback on GitHub, use a GitHub-hosted attachment. For the full IIS-hosted video, use the clickable thumbnail and open it in your browser. [GitHub’s video hosting documentation](https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/about-anonymized-urls)

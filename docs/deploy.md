# DeskSync Deploy for Windows

DeskSync Deploy uses the existing encrypted sync share to carry signed release jobs and signed status receipts. The Windows Deploy tab shows verified receipts and raises tray alerts for new results while the app is running. A separate Windows scheduled task polls every minute, including when the dashboard is closed.

## Workstation setup

1. Use PowerShell 7.2 or later. Pull this repository and run the scripts directly from its checkout.
2. Locate the synced `IIS Handoff/DeskSync Deploy/Test` folder. Obtain the server receipt public key and its SHA-256 fingerprint from the server operator through a trusted channel.
3. Run [Initialize-DeskSyncDeployClient.ps1](../scripts/deploy/Initialize-DeskSyncDeployClient.ps1) with the handoff path, a unique `-KeyId`, the receipt public key path, and `-ReceiptKeySha256`. It creates a local request signing key under `%LocalAppData%\Afrosoftware\DesksyncDeploy` and puts only its public key in `Enrollment`. Send the reported public-key fingerprint to the operator for enrollment. The operator verifies it and permits only the intended project IDs.
4. On the enrolled workstation, use the submit command for an approved commit and actual built artifact. Start with the default dry run.

~~~powershell
$handoff = Join-Path $myDeskSyncRoot 'IIS Handoff\DeskSync Deploy\Test'
$keys = Join-Path $env:LOCALAPPDATA 'Afrosoftware\DesksyncDeploy'
$job = .\scripts\deploy\Invoke-DeskSyncDeploy.ps1 -Handoff $handoff -Project lifeman-desktop -Commit $approvedCommit -Version $releaseVersion -Artifact $installer -KeyId creator-workstation -RequestKey (Join-Path $keys 'creator-workstation-private.pem')
.\scripts\deploy\Invoke-DeskSyncDeploy.ps1 -Handoff $handoff -ReceiptPublicKey (Join-Path $keys 'receipt-public.pem') -StatusId $job.id
~~~

Keep the same request ID if resuming a local submission after an interrupted artifact copy. Once its manifest exists, use the status command. The server may report waiting while DeskSync brings over the artifact. The signed manifest includes the expected length and SHA-256. Never stage a signing key, deployment credentials, or executable scripts in the inbox.

## Server setup

Keep the worker, configuration, pinned publisher scripts, verification keys, state, and approvals in an operator-managed directory on the server. Put only the `Inbox`, `Receipts`, and `Enrollment` folders in the sync share. Keep the server receipt private key readable only by the worker identity and administrators. Give the worker write access to its own `State` and the handoff, and read access to trusted local code and fixtures. Deploy the worker and the protocol together.

The following shape is an example. The `commits` list records approved release commits. The publisher script and its SHA-256 stay in server policy. All publisher parameter names and fixed arguments come from that policy.

~~~json
{
  "schema": 1,
  "handoff": "D:/DeskSync/IIS Handoff/DeskSync Deploy/Test",
  "enableProduction": false,
  "receiptPrivateKey": "C:/ProgramData/DeskSyncDeploy/Server/Keys/receipt-private.pem",
  "submitters": {
    "creator-workstation": {
      "publicKey": "C:/ProgramData/DeskSyncDeploy/Server/Keys/creator-workstation-public.pem",
      "projects": ["lifeman-desktop"]
    }
  },
  "projects": {
    "lifeman-desktop": {
      "commits": ["<approved 40-character Git commit>"],
      "publisher": "Publishers/Publish-LifeManDesktop.ps1",
      "publisherSha256": "<SHA-256 of local publisher script>",
      "extension": ".exe",
      "maxBytes": 1073741824,
      "artifactParameter": "Installer",
      "versionParameter": "Version",
      "dryRunArguments": {
        "LifeManWebRoot": "C:/ProgramData/DeskSyncDeploy/Server/Fixtures/LifeMan",
        "SuiteWebRoot": "C:/ProgramData/DeskSyncDeploy/Server/Fixtures/Suite",
        "SuitePublicKey": "C:/ProgramData/DeskSyncDeploy/Server/Keys/suite-public.pem"
      }
    }
  }
}
~~~

Create `State/Journal`, `State/Work` and `Approvals` beside the configuration. Generate a separate RSA keypair for server receipts and give clients the public key and fingerprint. Verify workstation public keys before enrolling them. Register the poller with [Install-DeskSyncDeployTask.ps1](../scripts/deploy/Install-DeskSyncDeployTask.ps1) as an administrator using an installed PowerShell path accessible to Local Service. The task runs independently of the tray or desktop session.

## LifeMan and the Suite

Seed the test root with a copy of the current signed Desktop Suite catalog and the Suite public key. Use a separate empty LifeMan downloads directory. The pinned LifeMan publisher validates the signature and release version before printing its `-WhatIf` plan. Its release artifact is hashed but never executed. The successful test should leave both fixture and live catalog bytes unchanged.

For LifeMan production, verify the intended release artifact came from the approved commit and has the requested version. Configure separate production arguments and a publisher identity that can use the existing Suite signing key and write the approved download roots. Verify signing under that worker identity without exporting the key. A manually approved release needs a local `Approvals/<id>.json` with the exact `requestSha256` from the signed, blocked receipt. Keep approval files off the sync share. The current server runs LifeMan in the test roots with production disabled for that project.

After an approved LifeMan publish, LifeMan's script adds the versioned installer under lifeman.xyz and updates the signed AfroSoftware Windows Suite catalog used by the Suite. Verify the resulting catalog signature, encoded version, URL, length and download hash. This path is independent of Android.

For another app or website, add its own approved project, release commit, pinned publisher, dry-run fixture and appropriate artifact type. A website publisher should stage and verify a static package before any release promotion. The existing PeteZDj website staging task can continue staging its own packages independently.

## Retries and logs

The worker records a durable start before launching a publisher. Repeated request IDs return their existing receipt. If the worker exits after starting a publisher, reconcile the target and server logs before attempting a new release. A new request for the same version can run after a verified rollback or a failed preflight. The Deploy tab shows the signed result, including rejected, blocked, failed and successful jobs. Publisher logs remain in server-only `State/Work`.

## Foodlog and AfroSoftware Suite automation

On the server, use `autoPromoteSubmitters` on named projects to allow production without an individual approval file. A production request must come from an enrolled signing key with that project grant. Email addresses are account labels. The request signature authenticates a release. A project can accept exact commit pins or commits already on its configured GitHub main branch. The worker performs a pinned publisher preflight before it writes a production start.

- **Foodlog web** uses `New-FoodlogWebRelease.ps1` to build a ZIP from a clean approved checkout. Its versioned assets and manifest bind the ZIP to the signed request. The publisher verifies new assets before switching the page and service worker.
- **Foodlog Android** uses the existing Foodlog website signing identity. Build and sign on the authorized signing machine. The server checks the certificate, package, version and install-update permission. The Foodlog website feed and the signed AfroSoftware Android catalog reference verified copies of the same APK.
- **Suite Windows and Android** use the existing Suite catalog key in the scheduler account's CNG store. The publisher verifies the current signed catalog, updates the matching product, and preserves the other catalog rows.

For projects that set `requiresUpgradeSmoke`, test the exact APK on an Android device by installing it over the current release and launching it. Submit that APK with `-UpgradeFrom` and `-UpgradeSmokePassed` as well as the regular production arguments. The worker signs a blocked receipt when that evidence is missing. It rejects an attestation for an APK with a different hash or a tested previous version that differs from the live feed.

Each publisher verifies public assets and feeds before it returns success. The transaction retains the previous files on the server and restores them if verification fails.
## Submit from the signed-in Windows client

DeskSync for Windows includes `Submit-DeskSyncRelease.ps1` next to `Desksync.exe`. The command checks the active AfroSoftware session, reads the installed client's sync-folder setting and uses the enrolled workstation key in the local profile. A server operator approves each project once. The signed request and artifact travel through DeskSync, and the Deploy tab shows the signed result.

Call the script with `-Project`, `-Artifact` and `-ReleaseManifest`. The manifest supplies `version`, `source.commit`, and the artifact filename, length and SHA-256 under `artifacts`. The default is a dry run. Add `-Production` to request publication or use `-StatusId` to read a signed receipt. The installer includes the existing lower-level command for custom profiles.

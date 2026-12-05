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

For production, first verify the intended release artifact actually came from the approved commit and has the requested version. Configure separate production arguments and a publisher identity that can use the existing Suite signing key and write the approved download roots. The test worker uses Local Service, so verify production signing under its intended identity without exporting the key. Production must be explicitly enabled in server policy and needs a trusted local `Approvals/<id>.json` with the exact `requestSha256` from the signed, blocked receipt. Keep those approval files off the sync share. Do not switch the test profile to live roots.

After an approved LifeMan publish, LifeMan's script adds the versioned installer under lifeman.xyz and updates the signed AfroSoftware Windows Suite catalog used by the Suite. Verify the resulting catalog signature, encoded version, URL, length and download hash. This path is independent of Android.

For another app or website, add its own approved project, release commit, pinned publisher, dry-run fixture and appropriate artifact type. A website publisher should stage and verify a static package before any release promotion. The existing PeteZDj website staging task can continue staging its own packages independently.

## Retries and logs

The worker records a durable start before launching a publisher. Repeated request IDs return their existing receipt. If the worker exits after starting a publisher, reconcile the target and server logs before attempting a new release. A second production request for the same project/version stays blocked after any prior execution attempt. The Deploy tab shows the signed result, including rejected, blocked, failed and successful jobs. Publisher logs remain in server-only `State/Work`.

# Run it in your own environment

This takes the code from the repository to a running service in three levels. Each level stands on its own
and ends with a check that tells you it worked. Stop at the level you need.

| Level | What you get | What you need | Time |
|---|---|---|---|
| [1. On your machine](#level-1-on-your-machine) | The whole journey with no phone: tests, the service, the reset form, the stand-in services | .NET 10 SDK, PowerShell | 10 minutes |
| [2. In a container](#level-2-in-a-container-no-azure) | The same service as the image that is deployed, with no Azure. This is the isolated set-up for restart testing | Docker | 10 minutes |
| [3. In your own Azure](#level-3-in-your-own-azure-with-a-phone-number) | A phone number that answers, the voice agent, and the reset form over HTTPS | An Azure subscription that may lease a phone number, Azure CLI | About an hour |

Every command is PowerShell 7 (`pwsh`); Windows PowerShell 5.1 lacks some of what they use. Nothing here needs
a secret from this repository: there are none in it.

**What was run, and what was not.** Levels 1 and 2 were run from a fresh clone of the repository, as
written here, on 2026-12-14. The commands in level 3 are the ones the hosted demo was built with, with its
names replaced by variables; they have not been run again end to end in an empty subscription, and the
phone number step describes the portal where the demo used the REST API. Treat a failure there as a likely
difference between subscriptions, and see [If something does not work](#if-something-does-not-work).

## Get the code

```powershell
git clone https://github.com/OmniTenantAI/voice-password-reset.git
cd voice-password-reset
git checkout <commit_sha from the submission>
```

The repository is public, so you need no access to clone it. Run every later command from this folder, the
repository's root.

## Level 1: on your machine

Requires the .NET 10 SDK, or a later SDK with the .NET 10 runtime installed
(`dotnet --list-runtimes` shows `Microsoft.AspNetCore.App 10.x`). No Azure access and no network beyond
restoring NuGet packages.

**1. Run the tests.**

```powershell
dotnet test
```

It ends with a line beginning `Passed!` and `Failed: 0`. The suite takes about a minute and a half.

**2. Start the service.** Leave this terminal open.

```powershell
dotnet run --project src/VoiceReset.Api --launch-profile http
```

It is ready when it prints `Now listening on: http://localhost:5080`. This is the Development environment:
the stand-in identity issuer, reset backend, inbox and tickets run inside the process, and the `/dev` routes
and the demo console are open without a key.

**3. Check it.** In a second terminal:

```powershell
Invoke-RestMethod http://localhost:5080/healthz
```

You should see `status: ok`, `telephony: False`, `standInServices: True`, and in `commit` the commit you
checked out.

**4. Walk one password reset.** Any of these three, all over the same routes:

```powershell
./scripts/try-it.ps1 -Auto
```

- **`./scripts/try-it.ps1 -Auto`** runs the whole journey hands-off and prints what the reset system
  reported and the ticket. Without `-Auto` it opens the reset form in your browser and waits for you to type
  the password.
- **`http://localhost:5080/demo`** is a console with the call, the caller's inbox and the backend's state
  side by side.
- **[TRY-IT-LOCALLY.md](TRY-IT-LOCALLY.md)** is the same journey by hand, one command at a time.

**It worked if** the script ends with `Result: reset confirmed from the reset system's receipt.` and a
ticket line with `outcome=Resolved`. The stand-in accounts are `AB1234` and `CD5678`, which starts locked.

**5. Optional: attack it.**

```powershell
pwsh scripts/assess.ps1 -Run probe,journey -BaseUrl http://localhost:5080 -Submission docs/submission.template.json -NoReport
```

This sends the bad input and the failure paths described in [SETUP.md](SETUP.md#checking-a-submission-and-attacking-a-deployment),
in about a minute and a half, and ends with `Result: 48 passed, 0 failed, 1 skipped.` The skipped check is
the one that the dev routes refuse a request without the key, which a Development run leaves open by design.
It ends by tripping the form's rate limit for a minute.

The tool reads a submission file. The completed one was added to the repository after the pinned commit, so a
clone at that commit does not have it.
`-Submission docs/submission.template.json` stands in for it on any run that names `-BaseUrl` and leaves out
the `json` part.

**To stop:** Ctrl+C in the first terminal. **To start clean:** delete `src/VoiceReset.Api/data/`.

## Level 2: in a container, no Azure

This is the image that gets deployed, run with every `Voice__*` setting left unset: it takes no calls and
serves the form, the recovery core and the reconciler. It needs no Azure resource and no production access.

**1. Build the image,** telling it which commit it is.

```powershell
docker build --build-arg GIT_COMMIT=$(git rev-parse HEAD) -t voicereset .
```

**2. Choose a key** for the `/dev` routes, at least 16 characters, and keep it in a variable. Outside
Development the service refuses to start with the dev routes on and no key.

```powershell
$devKey = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
```

**3. Run it,** with a volume for the session store.

```powershell
docker run --rm -p 8080:8080 -v voicereset-data:/data `
  -e Mocks__Enabled=true -e Mocks__DevEndpoints=true -e "Mocks__DevKey=$devKey" `
  -e Mocks__ResetBaseUrl=http://localhost:8080/reset voicereset
```

**4. Check it.** In a second terminal, with the same `$devKey`:

```powershell
Invoke-RestMethod http://localhost:8080/healthz
Invoke-WebRequest http://localhost:8080/dev/tickets -SkipHttpErrorCheck | Select-Object StatusCode
Invoke-RestMethod http://localhost:8080/dev/tickets -Headers @{ 'x-dev-key' = $devKey }
```

**It worked if** `/healthz` reports the commit you built from, the second command answers `401`, and the
third prints nothing, which is an empty list of tickets. To use the demo pages in a browser, enter the key once at
`http://localhost:8080/demo/unlock`.

**5. Walk the journey** against the container. Write the key to a file outside the repository, then:

```powershell
Set-Content ../voicereset-dev-key.txt $devKey
pwsh scripts/assess.ps1 -Run journey -BaseUrl http://localhost:8080 -DevKeyFile ../voicereset-dev-key.txt -Submission docs/submission.template.json -NoReport
```

It ends with `Result: 32 passed, 0 failed, 0 skipped.`

**Restart testing.** Stop the container and run step 3 again. The sessions are still there, because the
SQLite file is on the volume. The stand-in services are not: they live in the process's memory. A session
that was waiting on a reset therefore ends as unconfirmed after a restart, which is the truthful outcome.
Restart behaviour against services that keep their own state needs the real mock services
([SETUP.md, "Plugging in the mock enterprise services"](SETUP.md#plugging-in-the-mock-enterprise-services))
and is otherwise covered by the tests named `After_a_restart_*`.

**To run it against your mock services instead of the stand-ins,** replace the four `Mocks__*` settings
with the `Enterprise__*` settings listed in that section. The `/dev` routes and the demo pages are then not
served at all.

**To clean up:** `docker volume rm voicereset-data` and `docker rmi voicereset`.

## Level 3: in your own Azure, with a phone number

This builds what the hosted demo is: one resource group holding an Azure Communication Services (ACS)
resource with a toll-free number, an Azure AI Foundry resource for the voice model, a container registry,
and the service in Azure Container Apps. Deleting the group removes all of it.

**What it costs.** The number has a monthly fee, calls and the voice model are billed by use, and the
container runs one small always-on replica. Check current prices before you start; nothing here is free.

**Before you start**

- Azure CLI, signed in (`az login`), with the subscription you want selected (`az account show`).
- Permission to create resources and role assignments in that subscription (Owner, or Contributor plus
  User Access Administrator).
- A subscription that may lease a phone number. Free-trial and some credit-based subscriptions may not.
- Two CLI extensions and the resource providers:

```powershell
az extension add --name containerapp --upgrade
az extension add --name communication --upgrade
foreach ($p in 'Microsoft.App', 'Microsoft.OperationalInsights', 'Microsoft.Communication', 'Microsoft.CognitiveServices', 'Microsoft.ContainerRegistry', 'Microsoft.EventGrid') { az provider register --namespace $p --wait }
```

Run the steps in order **in one PowerShell window**: later steps use the variables set by earlier ones.

**1. Names and the resource group.** The region must be one that offers Voice Live; the demo uses `eastus2`.

```powershell
$rg = 'rg-voicereset'; $loc = 'eastus2'; $app = 'voicereset'; $envName = 'cae-voicereset'
$suffix = -join ((48..57) + (97..102) | Get-Random -Count 5 | ForEach-Object { [char]$_ })
$ai = "voicereset-$suffix"; $acsName = "acs-voicereset-$suffix"; $acr = "acrvoicereset$suffix"
az group create --name $rg --location $loc
```

**2. The voice model's resource.** No model deployment is created; Voice Live serves the model.

```powershell
az cognitiveservices account create --name $ai --resource-group $rg --kind AIServices --sku S0 --location $loc --custom-domain $ai --yes
```

**3. The ACS resource.**

```powershell
$props = '{\"dataLocation\":\"United States\"}'
az resource create --resource-group $rg --name $acsName --resource-type Microsoft.Communication/communicationServices --location global --api-version 2023-04-01 --properties $props
$acsId = az resource show -g $rg -n $acsName --resource-type Microsoft.Communication/communicationServices --query id -o tsv
$acsHost = az resource show --ids $acsId --query properties.hostName -o tsv
$acsImmutable = az resource show --ids $acsId --query properties.immutableResourceId -o tsv
```

If the properties are refused as invalid JSON, your shell passes quotes differently: put the JSON in a file
and pass `--properties "@acs.json"`.

**4. The phone number.** In the Azure portal open the ACS resource, then **Phone numbers**, **Get**:
country United States, number type **Toll-free**, use case **An application will be making calls or sending
messages**, calling **Receive calls**, SMS **None**. Buy one number.

The demo's number was bought with the same choices through the phone numbers REST API, not the portal, so
the portal's wording may differ from the above. The number can call in a minute or two after purchase.
Do not publish it.

**5. The image.** The registry builds it from your clone, so no local Docker is needed.

```powershell
az acr create --name $acr --resource-group $rg --location $loc --sku Basic --admin-enabled false
$sha = git rev-parse HEAD; $tag = $sha.Substring(0, 12)
az acr build --registry $acr --image "voicereset:$tag" --build-arg "GIT_COMMIT=$sha" .
```

**6. The service.** The address is known before the app exists, so its settings can name it. The two secrets
are generated here and stored as app secrets; they are never written to a file.

```powershell
az containerapp env create --name $envName --resource-group $rg --location $loc
$domain = az containerapp env show --name $envName --resource-group $rg --query properties.defaultDomain -o tsv
$fqdn = "$app.$domain"
$devKey = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
$gridSecret = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))

az containerapp create --name $app --resource-group $rg --environment $envName `
  --image "$acr.azurecr.io/voicereset:$tag" `
  --registry-server "$acr.azurecr.io" --registry-identity system --system-assigned `
  --ingress external --target-port 8080 --transport auto `
  --min-replicas 1 --max-replicas 1 --cpu 0.25 --memory 0.5Gi `
  --secrets "dev-key=$devKey" "eventgrid-secret=$gridSecret" `
  --env-vars ASPNETCORE_FORWARDEDHEADERS_ENABLED=true Mocks__Enabled=true Mocks__DevEndpoints=true `
    Mocks__DevKey=secretref:dev-key "Mocks__ResetBaseUrl=https://$fqdn/reset" `
    "Voice__PublicBaseUrl=https://$fqdn" "Voice__AcsEndpoint=https://$acsHost" "Voice__AcsResourceId=$acsImmutable" `
    Voice__EventGridSecret=secretref:eventgrid-secret "Voice__VoiceLiveEndpoint=https://$ai.services.ai.azure.com"
```

- **One replica, always on.** The session store is a SQLite file inside the container and a call's audio is
  held by one process, so the app must not scale out or to zero.
- **`--registry-identity system`** gives the app's identity `AcrPull` on the registry. No registry password
  is used.
- **No volume is mounted,** as in the demo, so sessions do not survive the container being replaced. Mount
  Azure Files at `/data` if you need them to.
- **To read the caller's inbox without the key** while on a call, add `Mocks__OpenInbox=true`. Anyone with
  the address can then read the codes and links sent to the two stand-in accounts. The console and `/dev`
  stay behind the key.

**7. Let the service use ACS and the voice model.** No key or connection string is configured anywhere;
the app's own identity is given two roles.

```powershell
$principal = az containerapp show --name $app --resource-group $rg --query identity.principalId -o tsv
$aiId = az cognitiveservices account show --name $ai --resource-group $rg --query id -o tsv
az role assignment create --assignee-object-id $principal --assignee-principal-type ServicePrincipal --role 'Cognitive Services User' --scope $aiId
az role assignment create --assignee-object-id $principal --assignee-principal-type ServicePrincipal --role 'Contributor' --scope $acsId
```

`Contributor` is broader than answering calls needs; it is scoped to the one ACS resource. A new role can
take a few minutes to apply. If the first call is not answered, wait five minutes and restart the app:

```powershell
$rev = az containerapp revision list --name $app --resource-group $rg --query "[?properties.active].name | [0]" -o tsv
az containerapp revision restart --name $app --resource-group $rg --revision $rev
```

**8. Send incoming calls to the service.** The app must be running: Event Grid checks the address before
it accepts the subscription.

```powershell
az eventgrid event-subscription create --name incoming-call --source-resource-id $acsId `
  --endpoint "https://$fqdn/api/events/incoming-call" --endpoint-type webhook `
  --included-event-types Microsoft.Communication.IncomingCall `
  --delivery-attribute-mapping x-webhook-secret static $gridSecret true `
  --max-delivery-attempts 3 --event-ttl 2
```

Three attempts and a two-minute lifetime, because a call rings for about 30 seconds: a later delivery would
answer nobody.

**9. Check it.**

```powershell
Invoke-RestMethod "https://$fqdn/healthz"
Invoke-WebRequest "https://$fqdn/dev/tickets" -SkipHttpErrorCheck | Select-Object StatusCode
Invoke-RestMethod "https://$fqdn/dev/tickets" -Headers @{ 'x-dev-key' = $devKey }
```

**It worked if** `/healthz` shows your commit and `telephony: True`, the second command answers `401`, and
the third prints nothing, which is an empty list of tickets.

**10. Call it.** Open `https://$fqdn/demo/unlock` in a browser, enter the key (`$devKey`), and go to
`https://$fqdn/demo/inbox`. Call the number, give the account `AB1234` by voice or as `221234#` on the
keypad, read the code from the inbox page, ask for the link, open it from the inbox and type a new password.

**It worked if** the agent confirms the reset after you submit the form, reads out a ticket reference, and
says goodbye once. `https://$fqdn/demo` shows the ticket as `Resolved`.

If you close the window, `$devKey` is gone and cannot be read back in plain text from a script without
extra permission. Set a new one with
`az containerapp secret set --name $app --resource-group $rg --secrets "dev-key=<new key>"` and restart the
app as in step 7.

**11. Test it without a phone.** The same tool that produced the reports in the submission runs against
your deployment. The spoken cases need Windows.

```powershell
Set-Content ../voicereset-dev-key.txt $devKey
pwsh scripts/assess.ps1 -Run probe,journey -BaseUrl "https://$fqdn" -DevKeyFile ../voicereset-dev-key.txt -Submission docs/submission.template.json
pwsh scripts/assess.ps1 -Run plan -BaseUrl "https://$fqdn" -DevKeyFile ../voicereset-dev-key.txt -Submission docs/submission.template.json -Case whole-journey-by-voice
```

**To deploy a newer commit:** repeat step 5, then

```powershell
az containerapp update --name $app --resource-group $rg --image "$acr.azurecr.io/voicereset:$tag"
```

Replacing the container also empties the stand-in services and the session store.

**To use your mock services instead of the stand-ins,** set the `Enterprise__*` settings from
[SETUP.md, "Plugging in the mock enterprise services"](SETUP.md#plugging-in-the-mock-enterprise-services)
with `az containerapp update --set-env-vars`, the credentials as app secrets, and remove the four
`Mocks__*` settings. `/healthz` then shows `"recovery":"http"`.

### If something does not work

| What you see | Likely cause |
|---|---|
| The container exits at startup | The log names the missing setting: `az containerapp logs show --name $app --resource-group $rg --tail 50`. Outside Development the dev routes need `Mocks__DevKey` of at least 16 characters. |
| `/healthz` shows `telephony: False` | One of `Voice__PublicBaseUrl`, `Voice__AcsEndpoint` or `Voice__VoiceLiveEndpoint` is unset. |
| The event subscription is refused | The app was not answering at `https://$fqdn/api/events/incoming-call` when Event Grid checked it. Check `/healthz` and run step 8 again. |
| The call rings and is never answered | The log shows whether the incoming-call event arrived. If it did not, check the subscription. If it did and answering failed, the ACS role has not applied yet: wait, then restart as in step 7. |
| The call is answered and is silent | The voice model's role has not applied yet, or the region does not offer Voice Live. The log line for the voice session opening says which. |
| The agent says a code was sent and none appears | The account is not `AB1234` or `CD5678`. An unknown account gets the same answer as a real one, by design, and no message. |

### Remove it

Delete the event subscription first, so no call is routed to a dead address, then release the number, then
delete the group.

```powershell
az eventgrid event-subscription delete --name incoming-call --source-resource-id $acsId
```

Release the number in the portal (the ACS resource, **Phone numbers**, **Release**), then:

```powershell
az group delete --name $rg --yes
```

The Foundry resource is kept in a soft-deleted state for a time after its group is deleted;
`az cognitiveservices account purge --name $ai --resource-group $rg --location $loc` removes it at once.

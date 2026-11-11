# Azure Consumption deployment

`main.bicep` defines a Windows Consumption (Y1) Function App, Storage, Application Insights and managed-identity
permissions, all in Germany West Central by default. The app is deployed as code, not as a container.
The template is deployment configuration, not evidence of a live Azure deployment.

Why Windows Consumption:
- Code-only deployment fits the free monthly grant (1 million executions, 400,000 GB-s).
- The timers (18:30 daily report, Monday weekly report, monthly statement) run on Berlin time through
  `WEBSITE_TIME_ZONE`. Linux Consumption and Flex Consumption ignore that setting.
- Linux Consumption is being retired; Windows Consumption is not.

Prerequisites: an Azure subscription/resource group, an existing Azure SQL database (free offer is fine), an
RBAC-enabled Key Vault in the same resource group, and an Azure Communication Services resource linked to a
verified email domain. Store the SQL connection string and ACS connection string as separate Key Vault secrets.
Never commit their values. Create the initial app users through the existing secure seed configuration or
provision them before enabling access. Configure SQL firewall/network access separately.

```powershell
az deployment group what-if --resource-group YOUR_GROUP --template-file infra/main.bicep --parameters appName=YOUR_APP keyVaultName=YOUR_VAULT databaseSecretName=YOUR_SQL_SECRET emailSecretName=YOUR_ACS_SECRET emailSenderAddress=YOUR_VERIFIED_SENDER
```

Review the result before running `az deployment group create` with the same arguments. Then publish the code:

```powershell
dotnet publish src/HousekeepingParser/HousekeepingParser.csproj -c Release -o publish
Compress-Archive publish/* app.zip -Force
az functionapp deployment source config-zip --resource-group YOUR_GROUP --name YOUR_APP --src app.zip
```

Expected cost: compute stays inside the free grant. Storage (blobs plus the small Azure Files content share)
costs a few cents a month. The content share needs a storage account key; the runtime itself uses managed identity.

The free Azure SQL offer pauses when idle or when its monthly allowance is used up. The first request after a
pause can take about a minute, so a morning run may need a retry.

After deployment run `tools/Test-AzureHosting.ps1 -ResourceGroup YOUR_GROUP -AppName YOUR_APP`.
Then verify backend health, a real PDF run and delivery to an intended test mailbox. SDK acceptance is not proof of inbox arrival.

No Azure CLI/account was available during this update, so cloud deployment and live email remain unverified.

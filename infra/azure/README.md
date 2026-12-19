# SlateCast Azure Container Apps Deployment

This folder provisions **SlateCast.Server.Web** on **Azure Container Apps (Consumption plan)** with strict isolation and scale-to-zero defaults.

## Isolation & Cost Guardrails
- Creates a brand-new resource group: `rg-screenmirror-cloud` (`eastus2` or `centralus`).
- Never modifies, inspects, or deploys into existing VMs or resource groups (specifically `vm-vpn-adguard`).
- Does **not** use Azure App Service Free (F1).
- Scale-to-zero: `--min-replicas 0 --max-replicas 1`.
- Footprint: `--cpu 0.25 --memory 0.5Gi`.
- Logs: `--logs-destination none` (prevents Log Analytics workspace charges).

## Dry Run First
```powershell
pwsh -File .\infra\azure\deploy-azure.ps1 -DryRun -Image "ghcr.io/<your-github-owner>/slatecast-server:latest"
```

## Optional Cellular TURN Traversal
When deploying for 4G/5G cellular networks behind symmetric NATs, pass:
```powershell
-TurnUrl "turn:your-turn-host:3478" -TurnUsername "<user>" -TurnCredential "<secret>"
```
Never commit TURN credentials or `azure-slatecast.local.json`.

# enterprise_integration_hub
## Local development: Cosmos DB emulator

OrderService stores orders in the `Orders` container (partition key `/customerId`) of database `hub`.
In Development it talks to the local Cosmos DB emulator (well-known public emulator key, safe to commit):

```powershell
docker run -d --name cosmos-emulator -p 8081:8081 -p 10250-10255:10250-10255 mcr.microsoft.com/cosmosdb/linux/azure-cosmos-emulator:vnext-preview
dotnet run --project src/services/OrderService --launch-profile https
```

The database and container are created on first use. Real environments set `Cosmos:ConnectionString` from Key Vault.

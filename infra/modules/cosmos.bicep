@description('Location for the Cosmos DB account.')
param location string

@description('Name of the serverless Cosmos DB account. Must be globally unique.')
param accountName string

@description('Cosmos DB SQL database name.')
param databaseName string

@description('Cosmos DB SQL container name used for Orleans grain storage.')
param containerName string

@description('Cosmos DB SQL container name used for Orleans cluster membership (ADR 0174). Partition key /ClusterId, which Orleans.Clustering.Cosmos requires.')
param membershipContainerName string

@description('Cosmos DB SQL container name used for Orleans durable reminders.')
param remindersContainerName string

@description('Cosmos DB SQL container name used for document RAG vector search (ADR 0007).')
param docChunksContainerName string

@description('Cosmos DB SQL container name used for the searchable chat-message projection (ADR 0061).')
param chatMessagesContainerName string

@description('Tags applied to the account.')
param tags object

// Serverless: pay-per-request, no provisioned throughput to size or pay for
// while idle — a good fit for a single-instance agent backend.
resource account 'Microsoft.DocumentDB/databaseAccounts@2026-03-15' = {
  name: accountName
  location: location
  tags: tags
  kind: 'GlobalDocumentDB'
  properties: {
    databaseAccountOfferType: 'Standard'
    consistencyPolicy: {
      defaultConsistencyLevel: 'Session'
    }
    locations: [
      {
        locationName: location
        failoverPriority: 0
        isZoneRedundant: false
      }
    ]
    capabilities: [
      { name: 'EnableServerless' }
      // NoSQL vector search for the document-RAG container below (ADR 0007). This is an
      // account-level capability; adding it to the existing account is an in-place update.
      { name: 'EnableNoSQLVectorSearch' }
    ]
    minimalTlsVersion: 'Tls12'
    disableLocalAuth: true
  }
}

// Pre-created (rather than left to the app's own IsResourceCreationEnabled
// auto-create path) so the partition key matches what Orleans.Persistence.Cosmos
// expects (/PartitionKey), and so the running app only ever needs the Cosmos
// *data-plane* role below — never the separate, classic-RBAC "Cosmos DB Operator"
// role that resource creation over AAD auth would otherwise require.
resource database 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases@2026-03-15' = {
  parent: account
  name: databaseName
  properties: {
    resource: {
      id: databaseName
    }
  }
}

resource container 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2026-03-15' = {
  parent: database
  name: containerName
  properties: {
    resource: {
      id: containerName
      partitionKey: {
        paths: ['/PartitionKey']
        kind: 'Hash'
      }
    }
  }
}

// Orleans cluster membership (ADR 0174). Pre-created for the same reason as the containers above: the account has
// disableLocalAuth: true and the AAD data-plane role cannot create containers, so UseCosmosClustering runs with
// IsResourceCreationEnabled = false. Partition key /ClusterId is Orleans.Clustering.Cosmos's own (spike S3: one
// version entity plus one entity per silo, all in the ClusterId partition). Tiny and write-light (an IAmAlive per silo
// every ~30 s), so no indexing tuning.
resource membershipContainer 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2026-03-15' = {
  parent: database
  name: membershipContainerName
  properties: {
    resource: {
      id: membershipContainerName
      partitionKey: {
        paths: ['/ClusterId']
        kind: 'Hash'
      }
    }
  }
}

// Pre-created for the same reason as the grain-state container above: the account has
// disableLocalAuth: true, and Cosmos's AAD data-plane RBAC cannot create databases or
// containers (see https://aka.ms/cosmos-native-rbac) — Orleans.Reminders.Cosmos's own
// IsResourceCreationEnabled auto-create path fails with a 403 (substatus 5300) for the
// same reason. Partition key path matches Orleans.Reminders.Cosmos's own default
// (ContainerProperties(containerName, "/PartitionKey")).
resource remindersContainer 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2026-03-15' = {
  parent: database
  name: remindersContainerName
  properties: {
    resource: {
      id: remindersContainerName
      partitionKey: {
        paths: ['/PartitionKey']
        kind: 'Hash'
      }
      indexingPolicy: {
        indexingMode: 'consistent'
        includedPaths: [
          { path: '/*' }
        ]
        excludedPaths: [
          { path: '/StartAt/?' }
          { path: '/Period/?' }
          { path: '/_etag/?' }
        ]
      }
    }
  }
}

// Document-RAG vector container (ADR 0007). Pre-created — like the containers above — because the
// account has disableLocalAuth: true and Cosmos AAD data-plane RBAC cannot create containers, so
// CosmosDocumentIndex never creates on use. Partitioned by /ownerKey (the {userId}/{conversationId}
// grain key) so every retrieval is single-partition and owner-scoped. The 3072-dim
// text-embedding-3-large vector forces quantizedFlat (a flat index caps at 505 dims); at
// per-conversation scale (<1000 vectors) quantizedFlat is a full scan, which is correct and cheap.
// The /embedding vector path is excluded from normal indexing (it is served by the vector index).
resource docChunksContainer 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2026-03-15' = {
  parent: database
  name: docChunksContainerName
  properties: {
    resource: {
      id: docChunksContainerName
      partitionKey: {
        paths: ['/ownerKey']
        kind: 'Hash'
      }
      vectorEmbeddingPolicy: {
        vectorEmbeddings: [
          {
            path: '/embedding'
            dataType: 'float32'
            distanceFunction: 'cosine'
            dimensions: 3072
          }
        ]
      }
      indexingPolicy: {
        indexingMode: 'consistent'
        includedPaths: [
          { path: '/*' }
        ]
        excludedPaths: [
          { path: '/embedding/*' }
          { path: '/_etag/?' }
        ]
        vectorIndexes: [
          {
            path: '/embedding'
            type: 'quantizedFlat'
          }
        ]
      }
    }
  }
}

// Chat-message search projection (ADR 0061). Pre-created for the same reason as every container
// above: disableLocalAuth: true means Cosmos AAD data-plane RBAC cannot create containers, so
// CosmosChatSearchIndex never creates on use. Partitioned by /userId — NOT by conversation — so a
// user's whole corpus is one logical partition and every search is single-partition and
// owner-scoped by construction. (The consequence is that deleting one conversation is a filtered
// delete within the partition, never a partition drop; see the ADR.)
//
// The full-text policy is declared HERE, at creation, even though v1 queries with CONTAINS: a
// container's full-text policy cannot be added afterwards, so declaring it now makes the eventual
// switch to BM25 (ORDER BY RANK FullTextScore) a query change rather than a second backfill.
// Language is en-US: it is GA and needs no preview enrollment. Dutch is NOT a supported FTS
// language; Dutch text still tokenizes and matches exactly, it just will not stem.
resource chatMessagesContainer 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2026-03-15' = {
  parent: database
  name: chatMessagesContainerName
  properties: {
    resource: {
      id: chatMessagesContainerName
      partitionKey: {
        paths: ['/userId']
        kind: 'Hash'
      }
      fullTextPolicy: {
        defaultLanguage: 'en-US'
        fullTextPaths: [
          {
            path: '/text'
            language: 'en-US'
          }
        ]
      }
      indexingPolicy: {
        indexingMode: 'consistent'
        includedPaths: [
          { path: '/*' }
        ]
        excludedPaths: [
          // /text is served by the full-text index below, so a range index on it buys nothing and
          // costs write RU and index storage on the largest property of every message — the same
          // reason /embedding is excluded from the vector container above.
          { path: '/text/?' }
          { path: '/_etag/?' }
        ]
        // REQUIRED by CosmosChatSearchIndex.BuildSearchSql, not an optimisation. Cosmos serves a
        // single-property ORDER BY from the default range index, but a MULTI-property one is a hard
        // 400 ("The order by query does not have a corresponding composite index that it can be
        // served from") without an explicit composite index. The search query orders by
        // conversationId then ordinal, so that pair must be declared here, in that sequence and
        // direction. Writes never needed it — UpsertItemAsync runs no query — so shipping without it
        // broke every read while indexing carried on silently, surfacing as an empty result list
        // rather than an error (search.js maps a non-ok response to zero hits).
        //
        // Unlike fullTextPolicy above, an indexing policy CAN be changed after creation: this
        // redeploys onto the existing container and reindexes in the background, with no migration
        // and no re-backfill. CompositeIndexMatchesTheSearchQueryTests pins it against the SQL.
        compositeIndexes: [
          [
            { path: '/conversationId', order: 'ascending' }
            { path: '/ordinal', order: 'ascending' }
          ]
        ]
        fullTextIndexes: [
          { path: '/text' }
        ]
      }
    }
  }
}

output accountName string = account.name
output documentEndpoint string = account.properties.documentEndpoint

param namePrefix string
param location string
param environmentKeyVaultName string

@secure()
param tenantId string

param prodLikeEnvironment bool
param logAnalyticsWorkspaceId string = ''
param auditLogAnalyticsWorkspaceId string = ''
param environment string
param migrationUsername string

var databaseName = 'correspondence'
var poolSize = prodLikeEnvironment ? 50 : 25

resource postgres 'Microsoft.DBforPostgreSQL/flexibleServers@2024-08-01' = {
  name: '${namePrefix}-dbserver'
  location: location
  tags: resourceGroup().tags
  properties: {
    version: '16'
    availabilityZone: environment == 'production' ? '2' : null
    storage: {
      storageSizeGB: environment == 'production' ? 8192 : prodLikeEnvironment ? 4096 : 32
      autoGrow: 'Enabled'
      tier: environment == 'production' ? 'P60' : prodLikeEnvironment ? 'P50' : 'P4'
    }
    backup: { backupRetentionDays: 35 }
    maintenanceWindow: {
      customWindow: 'Enabled'
      dayOfWeek: 1
      startHour: 3
      startMinute: 0
    }
    authConfig: {
      activeDirectoryAuth: 'Enabled'
      passwordAuth: 'Disabled'
      tenantId: tenantId
    }
    highAvailability: null
  }
  sku: environment == 'production'
    ? {
        name: 'Standard_D32ads_v5'
        tier: 'GeneralPurpose'
      }
    : prodLikeEnvironment 
    ? {
        name: 'Standard_E8ads_v5'
        tier: 'MemoryOptimized'
      }
    : {
        name: 'Standard_B1ms'
        tier: 'Burstable'
      }
}

resource database 'Microsoft.DBforPostgreSQL/flexibleServers/databases@2024-08-01' = {
  name: databaseName
  parent: postgres
  properties: {
    charset: 'UTF8'
    collation: 'nb_NO.utf8'
  }
}

resource extensionsConfiguration 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'azure.extensions'
  parent: postgres
  dependsOn: [database]
  properties: {
    value: 'UUID-OSSP,HSTORE,PG_CRON,PG_STAT_STATEMENTS,PGAUDIT'
    source: 'user-override'
  }
}

resource maxConnectionsConfiguration 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'max_connections'
  parent: postgres
  dependsOn: [database, extensionsConfiguration]
  properties: {
    value: prodLikeEnvironment ? '1000' : '50'
    source: 'user-override'
  }
}

resource workMemConfiguration 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'work_mem'
  parent: postgres
  dependsOn: [database, maxConnectionsConfiguration]
  properties: {
    value: prodLikeEnvironment ? '65536' : '4096'
    source: 'user-override'
  }
}

resource maintenanceWorkMemConfiguration 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'maintenance_work_mem'
  parent: postgres
  dependsOn: [database, workMemConfiguration]
  properties: {
    value: prodLikeEnvironment ? '2097151' : '99328'
    source: 'user-override'
  }
}

resource maxPreparedTransactions 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'max_prepared_transactions'
  parent: postgres
  dependsOn: [database, maintenanceWorkMemConfiguration]
  properties: {
    value: prodLikeEnvironment ? '3000' : '50'
    source: 'user-override'
  }
}

resource maxParallellWorkers 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'max_parallel_workers'
  parent: postgres
  dependsOn: [database, maxPreparedTransactions]
  properties: {
    value: '32'
    source: 'user-override'
  }
}

resource maxParallellWorkersPerGather 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'max_parallel_workers_per_gather'
  parent: postgres
  dependsOn: [database, maxParallellWorkers]
  properties: {
    value: '16'
    source: 'user-override'
  }
}

resource parallelSetupCost 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'parallel_setup_cost'
  parent: postgres
  dependsOn: [database, maxParallellWorkersPerGather]
  properties: {
    value: '5'
    source: 'user-override'
  }
}

resource parallelTupleCost 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'parallel_tuple_cost'
  parent: postgres
  dependsOn: [database, parallelSetupCost]
  properties: {
    value: '0.05'
    source: 'user-override'
  }
}

resource autovacuumVacuumScaleFactor 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'autovacuum_vacuum_scale_factor'
  parent: postgres
  dependsOn: [database, parallelTupleCost]
  properties: {
    value: '0.01'
    source: 'user-override'
  }
}

resource autovacuumVacuumThreshold 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'autovacuum_vacuum_threshold'
  parent: postgres
  dependsOn: [database, autovacuumVacuumScaleFactor]
  properties: {
    value: '5000'
    source: 'user-override'
  }
}

resource autovacuumAnalyzeScaleFactor 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'autovacuum_analyze_scale_factor'
  parent: postgres
  dependsOn: [database, autovacuumVacuumThreshold]
  properties: {
    value: '0.005'
    source: 'user-override'
  }
}

resource autovacuumNaptime 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'autovacuum_naptime'
  parent: postgres
  dependsOn: [database, autovacuumAnalyzeScaleFactor]
  properties: {
    value: '10'
    source: 'user-override'
  }
}

resource autovacuumMaxWorkers 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'autovacuum_max_workers'
  parent: postgres
  dependsOn: [database, autovacuumNaptime]
  properties: {
    value: '3'
    source: 'user-override'
  }
}

resource autovacuumCostLimit 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'autovacuum_vacuum_cost_limit'
  parent: postgres
  dependsOn: [database, autovacuumMaxWorkers]
  properties: {
    value: '400'
    source: 'user-override'
  }
}

resource autoVacuumCostDelay 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'autovacuum_vacuum_cost_delay'
  parent: postgres
  dependsOn: [database, autovacuumCostLimit]
  properties: {
    value: '10'
    source: 'user-override'
  }
}

resource sessionReplicationRole 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'session_replication_role'
  parent: postgres
  dependsOn: [database, autoVacuumCostDelay]
  properties: {
    value: 'Origin'
    source: 'user-override'
  }
}

resource cronDatabaseName 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'cron.database_name'
  parent: postgres
  dependsOn: [database, sessionReplicationRole]
  properties: {
    value: 'correspondence'
    source: 'user-override'
  }
}

// Query Store and pg_stat_statements configurations
resource sharedPreloadLibraries 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'shared_preload_libraries'
  parent: postgres
  dependsOn: [database, cronDatabaseName]
  properties: {
    value: 'pg_stat_statements,pg_cron,pgaudit'
    source: 'user-override'
  }
}

// Disable connection/disconnection logging and pgaudit catalog logging
resource logConnections 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'log_connections'
  parent: postgres
  dependsOn: [database, sharedPreloadLibraries]
  properties: {
    value: 'off'
    source: 'user-override'
  }
}

resource logDisconnections 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'log_disconnections'
  parent: postgres
  dependsOn: [database, logConnections]
  properties: {
    value: 'off'
    source: 'user-override'
  }
}

resource pgauditLogCatalog 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'pgaudit.log_catalog'
  parent: postgres
  dependsOn: [database, logDisconnections]
  properties: {
    value: 'off'
    source: 'user-override'
  }
}

resource logLinePrefix 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'log_line_prefix'
  parent: postgres
  dependsOn: [database, pgauditLogCatalog]
  properties: {
    value: 't=%m u=%u db=%d pid=[%p]:'
    source: 'user-override'
  }
}

resource pgStatStatementsTrack 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'pg_stat_statements.track'
  parent: postgres
  dependsOn: [database, logLinePrefix]
  properties: {
    value: 'all'
    source: 'user-override'
  }
}

resource pgStatStatementsMax 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'pg_stat_statements.max'
  parent: postgres
  dependsOn: [database, pgStatStatementsTrack]
  properties: {
    value: '10000'
    source: 'user-override'
  }
}

resource trackIoTiming 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'track_io_timing'
  parent: postgres
  dependsOn: [database, pgStatStatementsMax]
  properties: {
    value: 'on'
    source: 'user-override'
  }
}

resource pgQsQueryCaptureMode 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'pg_qs.query_capture_mode'
  parent: postgres
  dependsOn: [database, trackIoTiming]
  properties: {
    value: 'all'
    source: 'user-override'
  }
}

resource pgmsWaitSamplingQueryCaptureMode 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'pgms_wait_sampling.query_capture_mode'
  parent: postgres
  dependsOn: [database, pgQsQueryCaptureMode]
  properties: {
    value: 'all'
    source: 'user-override'
  }
}

resource metricsCollectorDatabaseActivity 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'metrics.collector_database_activity'
  parent: postgres
  dependsOn: [database, pgmsWaitSamplingQueryCaptureMode]
  properties: {
    value: 'on'
    source: 'user-override'
  }
}

resource metricsAutovacuumDiagnostics 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  name: 'metrics.autovacuum_diagnostics'
  parent: postgres
  dependsOn: [database, metricsCollectorDatabaseActivity]
  properties: {
    value: 'on'
    source: 'user-override'
  }
}



resource allowAzureAccess 'Microsoft.DBforPostgreSQL/flexibleServers/firewallRules@2024-08-01' = {
  name: 'azure-access'
  parent: postgres
  dependsOn: [database, metricsAutovacuumDiagnostics] // Needs to depend on database to avoid updating at the same time
  properties: {
    startIpAddress: '0.0.0.0'
    endIpAddress: '0.0.0.0'
  }
}

var adoConnectionUsername = environment == 'at23' ? 'product-correspondence-correspondence' : '${namePrefix}-app-identity'

module adoConnectionString '../keyvault/upsertSecret.bicep' = {
  name: 'adoConnectionString'
  params: {
    destKeyVaultName: environmentKeyVaultName
    secretName: 'correspondence-ado-connection-string'
    secretValue: 'Host=${postgres.properties.fullyQualifiedDomainName};Database=${databaseName};Port=5432;Username=${adoConnectionUsername};Ssl Mode=Require;Maximum Pool Size=${poolSize};options=-c role=azure_pg_admin;'
  }
}

module saveMigrationConnectionString '../keyvault/upsertSecret.bicep' = {	
  name: 'migrationConnectiionString'	
  params: {	
    destKeyVaultName: environmentKeyVaultName
    secretName: 'correspondence-migration-connection-string'	
    secretValue: 'Host=${postgres.properties.fullyQualifiedDomainName};Database=${databaseName};Port=5432;Username=${migrationUsername};Ssl Mode=Require;Maximum Pool Size=5;options=-c role=azure_pg_admin;'	
  }	
}

// Diagnostic settings for Query Store and monitoring
resource diagnosticSettings 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = if (logAnalyticsWorkspaceId != '') {
  name: 'QueryStoreDiagnostics'
  scope: postgres
  properties: {
    workspaceId: logAnalyticsWorkspaceId
    logs: [
      {
        category: 'PostgreSQLFlexQueryStoreRuntime'
        enabled: true
      }
      {
        category: 'PostgreSQLFlexQueryStoreWaitStats'
        enabled: true
      }
      {
        category: 'PostgreSQLFlexSessions'
        enabled: true
      }
    ]
  }
}

// Diagnostic settings for PostgreSQL Server Logs (PGAUDIT)
resource postgreSqlAuditDiagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = if (auditLogAnalyticsWorkspaceId != '') {
  name: 'PostgreSQLAuditLogs'
  scope: postgres
  properties: {
    workspaceId: auditLogAnalyticsWorkspaceId
    logs: [
      {
        category: 'PostgreSQLLogs'
        enabled: true
      }
    ]
  }
}



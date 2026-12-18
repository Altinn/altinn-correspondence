using './main.bicep'

param namePrefix = readEnvironmentVariable('NAME_PREFIX')
param location = 'norwayeast'
param environment = readEnvironmentVariable('ENVIRONMENT')

// secrets
param tenantId = readEnvironmentVariable('TENANT_ID')
param test_client_id = readEnvironmentVariable('TEST_CLIENT_ID')
param sourceKeyVaultName = readEnvironmentVariable('KEY_VAULT_NAME')
param storageAccountName = readEnvironmentVariable('STORAGE_ACCOUNT_NAME')
param storageAccountSku = readEnvironmentVariable('STORAGE_ACCOUNT_SKU')
param correspondenceBlobGroupId = readEnvironmentVariable('CORRESPONDENCE_BLOB_GROUP_ID')
param grafanaMonitoringPrincipalId = readEnvironmentVariable('GRAFANA_MONITORING_PRINCIPAL_ID')
param disMigrationJobPrincipalId = readEnvironmentVariable('DIS_MIGRATION_JOB_PRINCIPAL_ID', '')

param deploymentPrincipalId = readEnvironmentVariable('DEPLOYMENT_PRINCIPAL_ID')

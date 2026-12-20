targetScope = 'resourceGroup'
@description('Deploy to the resource group containing the controller VM.')
param vmName string
param vmRegion string
param workspaceId string
param workspaceRegion string
param actionGroupIds array = []
param installAgent bool = false
param collectEvents bool = true
param enableAlerts bool = false
param prefix string = 'anf-balancer'
param createWorkspace bool = false
param includeWorkbook bool = true

resource workspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' = if (createWorkspace) {
  name: last(split(workspaceId, '/'))
  location: workspaceRegion
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: 30
  }
}


resource vm 'Microsoft.Compute/virtualMachines@2024-07-01' existing = { name: vmName }
resource agent 'Microsoft.Compute/virtualMachines/extensions@2024-07-01' = if (installAgent) {
  parent: vm
  name: 'AzureMonitorWindowsAgent'
  location: vmRegion
  properties: {
    publisher: 'Microsoft.Azure.Monitor'
    type: 'AzureMonitorWindowsAgent'
    typeHandlerVersion: '1.0'
    enableAutomaticUpgrade: true
    autoUpgradeMinorVersion: true
  }
}
resource collection 'Microsoft.Insights/dataCollectionRules@2023-03-11' = if (collectEvents) {
  name: '${prefix}-events'
  location: workspaceRegion
  dependsOn: [workspace]
  kind: 'Windows'
  properties: {
    dataSources: {
      windowsEventLogs: [
        {
          name: 'controller'
          streams: ['Microsoft-Event']
          xPathQueries: ['Application!*[System[Provider[@Name=\'ANF.FSLogixBalancer\']]]']
        }
      ]
    }
    destinations: {
      logAnalytics: [
        {
          name: 'workspace'
          workspaceResourceId: workspaceId
        }
      ]
    }
    dataFlows: [
      {
        streams: ['Microsoft-Event']
        destinations: ['workspace']
      }
    ]
  }
}
resource association 'Microsoft.Insights/dataCollectionRuleAssociations@2023-03-11' = if (collectEvents) {
  scope: vm
  name: '${prefix}-link'
  properties: { dataCollectionRuleId: collection.id }
}
var source = 'Event | where _ResourceId =~ "${vm.id}" and Source == "ANF.FSLogixBalancer"'
var alerts = [
  {
    name: 'controller-silent'
    query: '${source} | where EventID == 1000 | summarize samples=count() | where samples == 0'
  }
  {
    name: 'agent-silent'
    query: 'Heartbeat | where _ResourceId =~ "${vm.id}" and Category == "Azure Monitor Agent" | summarize samples=count() | where samples == 0'
  }
  {
    name: 'sync-warning'
    query: '${source} | where (EventID between (4201 .. 4213)) or (EventID == 1000 and toint(extract("SyncIssues=([0-9]+)", 1, RenderedDescription)) > 0)'
  }
  {
    name: 'operation-fault'
    query: '${source} | where (EventID between (2000 .. 4999) and EventID !between (4201 .. 4213) and EventLevel in (1,2,3)) or (EventID == 1000 and toint(extract("OtherIssues=([0-9]+)", 1, RenderedDescription)) > 0)'
  }
]
resource alert 'Microsoft.Insights/scheduledQueryRules@2023-12-01' = [for entry in alerts: if(enableAlerts) {
  name: '${prefix}-${entry.name}'
  location: workspaceRegion
  dependsOn: [workspace]
  kind: 'LogAlert'
  properties: {
    enabled: true
    severity: 2
    scopes: [workspaceId]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT30M'
    autoMitigate: true
    criteria: {
      allOf: [
        {
          query: entry.query
          timeAggregation: 'Count'
          operator: 'GreaterThan'
          threshold: 0
          failingPeriods: {
            numberOfEvaluationPeriods: 1
            minFailingPeriodsToAlert: 1
          }
        }
      ]
    }
    actions: {
      actionGroups: actionGroupIds
    }
  }
}]

var panels = [
  {
    title: 'Latest heartbeat and test events'
    filter: 'EventID in (1000,1002)'
  }
  {
    title: 'Warnings, errors and recoveries'
    filter: 'EventLevel in (1,2,3) or EventID == 5100'
  }
  {
    title: 'Administrator changes, placement, storage and host evidence'
    filter: 'EventID !in (1000,1002)'
  }
]
var sections = [for panel in panels: {
  type: 3
  name: panel.title
  content: {
    version: 'KqlItem/1.0'
    title: panel.title
    query: '${source} | where ${panel.filter} | top 250 by TimeGenerated desc | project TimeGenerated, Computer, EventID, EventLevelName, RenderedDescription'
    timeContext: { durationMs: 86400000 }
    queryType: 0
    resourceType: 'microsoft.operationalinsights/workspaces'
    crossComponentResources: [workspaceId]
  }
}]
resource workbook 'Microsoft.Insights/workbooks@2022-04-01' = if(includeWorkbook) {
  name: guid(vm.id, prefix, 'operations')
  location: workspaceRegion
  kind: 'shared'
  dependsOn: [workspace]
  properties: {
    category: 'workbook'
    displayName: 'FSLogix Balancer - ${vmName}'
    sourceId: workspaceId
    serializedData: string({
      version: 'Notebook/1.0'
      items: sections
      isLocked: false
      fallbackResourceIds: [workspaceId]
    })
  }
}
output workbookId string = includeWorkbook ? workbook.id : ''

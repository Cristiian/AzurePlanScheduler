// Declarative alternative to deploy.ps1. Deploys the App Service Plan scaler
// (Automation Account + identity, ScalerApps variable, runbook, up/down schedules
// with parameter links, role assignments, and a failure-email alert).
//
// CAVEATS (see README.md "Bicep caveats"):
//  1. The runbook content cannot be inlined. Host Scale-AppServicePlan.ps1 at a
//     URL and pass it as `runbookContentUri` (GitHub raw, or a storage blob SAS).
//  2. The role assignments below target the plan and site as `existing` resources
//     in THIS resource group. If an app's plan/site live in another RG or
//     subscription, use deploy.ps1 (no such limit) or convert these to modules.

targetScope = 'resourceGroup'

@description('Automation Account name, e.g. my-automation')
param automationAccountName string

@description('Location for the Automation Account and schedules base time.')
param location string = resourceGroup().location

@description('App Service Plan name in THIS resource group.')
param planName string

@description('App Service (web app) name in THIS resource group.')
param siteName string

@description('JSON array for the ScalerApps variable (the runbook reads this). Keep it in sync with the plan/site above.')
param scalerAppsJson string

@description('Publicly reachable URL to Scale-AppServicePlan.ps1 (publishContentLink).')
param runbookContentUri string

@description('Email address for failure notifications.')
param notifyEmail string

@description('First occurrence of the up schedule (ISO 8601, must be in the future), e.g. 2026-12-07T07:00:00-06:00.')
param upStart string

@description('First occurrence of the down schedule (ISO 8601, must be in the future), e.g. 2026-12-07T21:00:00-06:00.')
param downStart string

@description('Time zone id for the schedules, e.g. "America/Mexico_City".')
param timeZone string = 'America/Mexico_City'

param runbookName string = 'Scale-AppServicePlan'
param actionGroupName string = 'scaler-alerts'
param actionGroupShortName string = 'AzScaler'

var weekDays = [ 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday' ]

// Built-in role definition IDs.
var webPlanContributorId = '2cc479cb-7b4d-49a8-b449-8c00fd0f0a4b' // Web Plan Contributor
var websiteContributorId = 'de139f84-1756-47ae-9be6-808fbbe84772' // Website Contributor

resource automation 'Microsoft.Automation/automationAccounts@2023-11-01' = {
  name: automationAccountName
  location: location
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    sku: {
      name: 'Basic'
    }
  }
}

resource scalerAppsVar 'Microsoft.Automation/automationAccounts/variables@2023-11-01' = {
  parent: automation
  name: 'ScalerApps'
  properties: {
    isEncrypted: false
    // Automation string variables are stored JSON-encoded; wrap the array literal.
    value: '"${replace(scalerAppsJson, '"', '\\"')}"'
  }
}

resource runbook 'Microsoft.Automation/automationAccounts/runbooks@2023-11-01' = {
  parent: automation
  name: runbookName
  location: location
  properties: {
    runbookType: 'PowerShell'
    logProgress: false
    logVerbose: false
    publishContentLink: {
      uri: runbookContentUri
    }
  }
}

resource upSchedule 'Microsoft.Automation/automationAccounts/schedules@2023-11-01' = {
  parent: automation
  name: 'weekday-up'
  properties: {
    frequency: 'Week'
    interval: 1
    startTime: upStart
    timeZone: timeZone
    advancedSchedule: {
      weekDays: weekDays
    }
  }
}

resource downSchedule 'Microsoft.Automation/automationAccounts/schedules@2023-11-01' = {
  parent: automation
  name: 'weekday-down'
  properties: {
    frequency: 'Week'
    interval: 1
    startTime: downStart
    timeZone: timeZone
    advancedSchedule: {
      weekDays: weekDays
    }
  }
}

resource upLink 'Microsoft.Automation/automationAccounts/jobSchedules@2020-01-13-preview' = {
  parent: automation
  name: guid(automation.id, 'weekday-up', runbookName)
  properties: {
    runbook: {
      name: runbookName
    }
    schedule: {
      name: 'weekday-up'
    }
    parameters: {
      Direction: 'Up'
    }
  }
  dependsOn: [ runbook, upSchedule ]
}

resource downLink 'Microsoft.Automation/automationAccounts/jobSchedules@2020-01-13-preview' = {
  parent: automation
  name: guid(automation.id, 'weekday-down', runbookName)
  properties: {
    runbook: {
      name: runbookName
    }
    schedule: {
      name: 'weekday-down'
    }
    parameters: {
      Direction: 'Down'
    }
  }
  dependsOn: [ runbook, downSchedule ]
}

// --- Role assignments on the existing plan and site (same-RG assumption) ---
resource plan 'Microsoft.Web/serverfarms@2023-12-01' existing = {
  name: planName
}

resource site 'Microsoft.Web/sites@2023-12-01' existing = {
  name: siteName
}

resource planRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(plan.id, automation.id, webPlanContributorId)
  scope: plan
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', webPlanContributorId)
    principalId: automation.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

resource siteRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(site.id, automation.id, websiteContributorId)
  scope: site
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', websiteContributorId)
    principalId: automation.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

// --- Notification: Action Group + failed-job metric alert ---
resource actionGroup 'Microsoft.Insights/actionGroups@2023-01-01' = {
  name: actionGroupName
  location: 'Global'
  properties: {
    groupShortName: actionGroupShortName
    enabled: true
    emailReceivers: [
      {
        name: 'email'
        emailAddress: notifyEmail
        useCommonAlertSchema: false
      }
    ]
  }
}

resource failedAlert 'Microsoft.Insights/metricAlerts@2018-03-01' = {
  name: '${automationAccountName}-failed'
  location: 'global'
  properties: {
    severity: 2
    enabled: true
    scopes: [ automation.id ]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT5M'
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          name: 'FailedJobs'
          metricNamespace: 'Microsoft.Automation/automationAccounts'
          metricName: 'TotalJob'
          operator: 'GreaterThanOrEqual'
          threshold: 1
          timeAggregation: 'Total'
          criterionType: 'StaticThresholdCriterion'
          dimensions: [
            {
              name: 'Runbook'
              operator: 'Include'
              values: [ runbookName ]
            }
            {
              name: 'Status'
              operator: 'Include'
              values: [ 'Failed' ]
            }
          ]
        }
      ]
    }
    actions: [
      {
        actionGroupId: actionGroup.id
      }
    ]
  }
}

output automationAccountId string = automation.id
output managedIdentityPrincipalId string = automation.identity.principalId

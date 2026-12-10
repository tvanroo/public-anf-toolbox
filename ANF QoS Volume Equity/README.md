# ANF QoS Volume Equity

Gives managed volumes an equal throughput allocation. This deployment selects `VolumeEquity` in the [unified ANF QoS runbook](../ANF%20QoS/README.md).

## Deploy

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2Ftvanroo%2Fpublic-anf-toolbox%2Fmain%2FANF%2520QoS%2520Volume%2520Equity%2Fdeploy%2Fazuredeploy.json)
[![Deploy to Azure Gov](deploy/deploytoazuregov.svg)](https://portal.azure.us/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2Ftvanroo%2Fpublic-anf-toolbox%2Fmain%2FANF%2520QoS%2520Volume%2520Equity%2Fdeploy%2Fazuredeploy-gov.json)

The Automation Account and runbook use mode-neutral names. To change the active policy, edit `ANF_QosMode` in the Automation Account. Pool scaling starts disabled. See the [configuration and upgrade guide](../ANF%20QoS/README.md) for threshold settings, monitoring permissions, and how to move an existing schedule.

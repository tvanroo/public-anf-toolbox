# ANF QoS Mimic Auto

Allocates throughput in proportion to each volume’s provisioned size. This deployment selects `MimicAuto` in the [unified ANF QoS runbook](../ANF%20QoS/README.md).

## Deploy

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2Ftvanroo%2Fpublic-anf-toolbox%2Fmain%2FANF%2520QoS%2520Mimic%2520Auto%2Fdeploy%2Fazuredeploy.json)
[![Deploy to Azure Gov](deploy/deploytoazuregov.svg)](https://portal.azure.us/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2Ftvanroo%2Fpublic-anf-toolbox%2Fmain%2FANF%2520QoS%2520Mimic%2520Auto%2Fdeploy%2Fazuredeploy-gov.json)

The Automation Account and runbook use mode-neutral names. To change the active policy, edit `ANF_QosMode` in the Automation Account. Pool scaling starts disabled. See the [configuration and upgrade guide](../ANF%20QoS/README.md) for threshold settings, monitoring permissions, and how to move an existing schedule.

# ANF QoS Self Leveling

Moves throughput toward volumes that report throughput limit events. This deployment selects `SelfLeveling` in the [unified ANF QoS runbook](../ANF%20QoS/README.md).

## Deploy

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2Ftvanroo%2Fpublic-anf-toolbox%2Fmain%2FANF%2520QoS%2520Self%2520Leveling%2Fdeploy%2Fazuredeploy.json)
[![Deploy to Azure Gov](deploy/deploytoazuregov.svg)](https://portal.azure.us/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2Ftvanroo%2Fpublic-anf-toolbox%2Fmain%2FANF%2520QoS%2520Self%2520Leveling%2Fdeploy%2Fazuredeploy-gov.json)

The Automation Account and runbook use mode-neutral names. To change the active policy, edit `ANF_QosMode` in the Automation Account. Pool scaling starts disabled. See the [configuration and upgrade guide](../ANF%20QoS/README.md) for threshold settings, monitoring permissions, and how to move an existing schedule.

## Legacy video demo

[![ANF QoS Self Leveling video demo](https://i.ytimg.com/vi/rBnVoKb-6zA/hqdefault.jpg)](https://www.youtube.com/embed/rBnVoKb-6zA?si=8EylTO078IEgq-IH&autoplay=0)

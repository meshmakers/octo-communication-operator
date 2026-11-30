---
description: "What the admission webhooks enforce on a DeploymentSite CR."
applies_to: src/CommunicationOperator/Webhooks/**, src/CommunicationOperator/Entities/**
---

# Webhooks

- `DeploymentSiteValidator` requires `Spec.DeploymentSiteRtId` to be a 24-character lowercase hex
  MongoDB ObjectId (the runtime id of the controller-side `RtDeploymentSite`). The spec has two fields,
  `TenantId` and `DeploymentSiteRtId`; the id, not a name, is the canonical identity, and the display
  name lives on the controller's `RtDeploymentSite.Name`. Every derived Kubernetes name is built from it
  via `K8sNaming.DnsName`. An empty or malformed id would otherwise surface only as a hub-side
  `FormatException` from the controller's `OperatorHub.RegisterDeploymentSiteAsync` and leave the CR stuck
  `Unregistered`. `TenantId` is deliberately not validated: it is a routing key, and the controller
  rejects an unknown tenant with its own typed exception.
- `DeploymentSiteMutator` is a no-op (`NoChanges()`).

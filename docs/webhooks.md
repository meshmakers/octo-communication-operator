---
description: "What the admission webhooks enforce on a DeploymentSite CR."
applies_to: src/CommunicationOperator/Webhooks/**, src/CommunicationOperator/Entities/**
---

# Webhooks

## Webhooks

- `DeploymentSiteValidator`: requires `Spec.PoolRtId` to be a
  24-character lowercase hex MongoDB ObjectId (the RtId of the
  controller-side `RtPool`). `Spec.PoolName` is optional — the rtId
  is the canonical pool identity, and the human-readable display name
  lives on the controller's `RtPool.Name` attribute. Every derived
  k8s name is built from `PoolRtId` via `K8sNaming.DnsName`. An empty
  / malformed `PoolRtId` would otherwise surface only as a hub-side
  `FormatException` from the controller's `OperatorHub.RegisterDeploymentSiteAsync`
  and leave the CR stuck Unregistered.
- `DeploymentSiteMutator`: currently a no-op (`NoChanges()`).

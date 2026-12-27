# Build the operator
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0-resolute AS build

ARG OCTO_PRIVATE_NUGET_SERVICE
ARG OCTO_PRIVATE_NUGET_CERTIFICATE
ARG OCTO_VERSION
ARG OCTO_CORE_LIB_VERSION
ARG OCTO_COMM_VERSION

COPY ${OCTO_PRIVATE_NUGET_CERTIFICATE} /usr/local/share/ca-certificates/nugetca.crt
RUN chmod 644 /usr/local/share/ca-certificates/nugetca.crt && update-ca-certificates

WORKDIR /operator

COPY ./ ./
RUN dotnet publish -c Release -o out -p:OctoNugetPrivateServer=${OCTO_PRIVATE_NUGET_SERVICE} ${OCTO_VERSION:+-p:OctoVersion=${OCTO_VERSION}} ${OCTO_CORE_LIB_VERSION:+-p:OctoCoreLibVersion=${OCTO_CORE_LIB_VERSION}} ${OCTO_COMM_VERSION:+-p:OctoCommVersion=${OCTO_COMM_VERSION}}

# The runner for the application
FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute AS final

# Install the helm CLI — the WorkloadReconciler shells out to `helm` to drive
# every workload deployment (helm upgrade --install / helm uninstall). Helm
# needs a writable config / cache directory, hence the HELM_*_HOME env vars
# below pointing at paths under /operator that the non-root operator-user owns.
#
# We pull the binary directly from get.helm.sh (CNAME for the official GitHub
# Releases) rather than via the baltocdn.com apt repo — the meshmakers-ci-agents
# pool does not allow outbound DNS to baltocdn.com.
ARG HELM_VERSION=v4.2.4
ARG TARGETARCH
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl ca-certificates \
    && curl -fsSL "https://get.helm.sh/helm-${HELM_VERSION}-linux-${TARGETARCH}.tar.gz" \
        | tar -xz -C /tmp \
    && mv "/tmp/linux-${TARGETARCH}/helm" /usr/local/bin/helm \
    && rm -rf "/tmp/linux-${TARGETARCH}" \
    && chmod +x /usr/local/bin/helm \
    && helm version --short \
    && apt-get clean \
    && rm -rf /var/lib/apt/lists/*

RUN groupadd -r k8s-operator && useradd -r -g k8s-operator -d /operator operator-user

WORKDIR /operator
COPY --from=build /operator/out/ ./
RUN mkdir -p /operator/.helm-config /operator/.helm-cache \
    && chown operator-user:k8s-operator -R /operator

USER operator-user

ENV HELM_CONFIG_HOME=/operator/.helm-config \
    HELM_CACHE_HOME=/operator/.helm-cache \
    HELM_DATA_HOME=/operator/.helm-config

ENTRYPOINT [ "dotnet", "Meshmakers.Octo.Communication.Operator.dll" ]

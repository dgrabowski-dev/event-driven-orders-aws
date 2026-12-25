#!/usr/bin/env bash
# Builds both Lambda packages for linux-arm64 into artifacts/lambda, where the CDK app expects them.
# ReadyToRun precompiles the code, which shortens cold starts.
set -euo pipefail
cd "$(dirname "$0")/.."

for project in Api Processor; do
  lower=$(echo "$project" | tr '[:upper:]' '[:lower:]')
  dotnet publish "src/Orders.$project/Orders.$project.csproj" \
    -c Release -r linux-arm64 --self-contained false \
    -p:PublishReadyToRun=true \
    -o "artifacts/lambda/$lower"
done

echo "Lambda packages are in artifacts/lambda"

#!/usr/bin/env sh
# Creates the DynamoDB Local tables. Safe to re-run.
set -e
for table in orders simulated-payments; do
  aws dynamodb create-table \
    --endpoint-url "$DYNAMODB_ENDPOINT" \
    --table-name "$table" \
    --attribute-definitions AttributeName=pk,AttributeType=S \
    --key-schema AttributeName=pk,KeyType=HASH \
    --billing-mode PAY_PER_REQUEST >/dev/null 2>&1 \
    && echo "Created $table" || echo "$table already exists"
done

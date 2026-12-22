#!/usr/bin/env bash
# Runs the functional tests and the full benchmark, then prints the dashboard location.
set -e
cd "$(dirname "$0")"
dotnet run -c Release -- all
echo "Open: $(pwd)/dashboard/dashboard.html"

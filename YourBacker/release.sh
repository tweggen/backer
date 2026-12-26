#!/bin/bash
# Works from any folder. Without the cd, dotnet would build the solution of the folder it was started in.
cd "$(dirname "${BASH_SOURCE[0]}")" || exit 1
rm -rf bin && dotnet build -c Release --self-contained && dotnet publish -c Release --self-contained

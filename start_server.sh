#!/usr/bin/env bash
# Run the server from source (needs the .NET 10 SDK). Optional argument: path to a config.yml.
cd "$(dirname "$0")" && exec dotnet run -c Release --project src/EncryptItVC.Server -- "$@"

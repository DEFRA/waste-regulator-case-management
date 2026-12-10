#!/bin/sh
# https://github.com/dotnet-outdated/dotnet-outdated
set -e # exit on error

if ! git diff --cached --quiet; then
  echo "Aborted: staged changes detected in git"
  exit 1
fi

if ! command -v dotnet-outdated
then
	# https://github.com/dotnet-outdated/dotnet-outdated
	dotnet tool install --global dotnet-outdated-tool
fi

dotnet outdated --upgrade # --version-lock Major

if git diff --quiet mise.toml Directory.Packages.props; then
  echo "No package updates available, nothing to do"
  exit 0
fi

echo "Running regression tests..."
dotnet test

echo "Committing upgrades..."
git commit --include mise.toml \
--include Directory.Packages.props \
--message "chore: Dependency upgrades (nuget)"

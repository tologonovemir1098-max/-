#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")/.."

echo "Вставь Neon connection string из Neon → Connect → ADO.NET."
echo "Ввод скрыт и не будет сохранён в репозитории."
read -rsp "Connection string: " CONNECTION
echo
if [[ -z "$CONNECTION" ]]; then
  echo "Пустая строка подключения."
  exit 1
fi

export ConnectionStrings__Default="$CONNECTION"
unset CONNECTION

if [[ ! -x ./.tools/dotnet-ef ]]; then
  dotnet tool install dotnet-ef --tool-path ./.tools --version 8.0.11
fi

dotnet restore Rbx.Api/Rbx.Api.csproj
./.tools/dotnet-ef database update --project Rbx.Api/Rbx.Api.csproj --startup-project Rbx.Api/Rbx.Api.csproj

echo "Миграции завершены."

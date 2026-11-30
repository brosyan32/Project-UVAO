# Сборка UVAO

На Windows установи .NET SDK 10 или новее. Выполни в корне репозитория:

```powershell
dotnet run --project src/UVAO/UVAO.csproj
```

Чтобы собрать приложение для распространения:

```powershell
dotnet publish src/UVAO/UVAO.csproj -c Release -o artifacts/UVAO
```

Для запуска готовой сборки нужен .NET Desktop Runtime 10. История изменений доступна в [CHANGELOG](../CHANGELOG.md).

| Каталог | Назначение |
| --- | --- |
| src/UVAO | Окно WPF, значок с туманом, медиасессии Windows и системные показатели |
| extensions/youtube-artwork | Дополнение для Chrome и Edge |
| assets | Кнопка скачивания и изображения для README |
| .github/workflows | Проверка сборки на Windows |

Три демонстрационных изображения создаёт сама панель. Запусти собранный UVAO.exe с аргументом `--gallery`. Рядом с программой появятся три PNG с примерами данных.

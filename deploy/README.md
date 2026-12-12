# Деплой и релизы

## Как устроено

| Что | Когда | Workflow |
|---|---|---|
| Проверки: тесты сайта и агента, типы, статическая сборка | пуш в любую ветку, кроме `main`, и PR | `.github/workflows/ci.yml` |
| Сайт → `device-check.umolab.ru` | пуш в `main` с изменениями в `web/`, вручную (Run workflow) | `.github/workflows/deploy-web.yml` |
| Релиз агента: установщик, ZIP, GitHub Release, файлы на сайте | тег `vX.Y.Z` | `.github/workflows/release.yml` |

**Сайт** собирается статически (`nuxt generate`) и раздаётся nginx из `/var/www/fastuser/data/www/device-check.umolab.ru`. Node.js на сервере не нужен. Выгрузка идёт через rsync с `--delay-updates`: новые файлы появляются разом. Папку `downloads/` деплой сайта не трогает.

**Релиз агента** собирается на Windows-раннере:
- `agent/build/publish.ps1 -Installer -Msix`: тесты, сборка сайта, встроенная в агента как дашборд, установщик Inno Setup, ZIP-архивы и пакет MSIX для Microsoft Store;
- smoke-тест: тихая установка, запуск консольной версии, удаление;
- GitHub Release;
- выкладка в `downloads/agent/` на сайте вместе с `latest.json` и его подписью `latest.json.sig`. Манифест читают страница `/agent` и сам агент (проверка обновлений); предыдущая версия удаляется;
- пакет MSIX — отдельный артефакт `store-package`: он загружается в Partner Center, см. [agent/msix/README.md](../agent/msix/README.md).

Переменные репозитория (`gh variable set …`):
- `MSIX_IDENTITY_NAME`, `MSIX_PUBLISHER`, `MSIX_PUBLISHER_DISPLAY_NAME` — идентификация пакета из Partner Center;
- `STORE_URL` — ссылка на приложение в Store; после неё на странице `/agent` появится кнопка Microsoft Store.

Версия берётся из тега. Её же стоит обновить в `agent/Directory.Build.props`.

```bash
git tag v0.2.1 && git push origin v0.2.1
```

## Разовая настройка сервера

```bash
bash deploy/setup-deploy-key.sh
```

Скрипт:
- делает папку сайта `user1:fastuser` с правами 2775, как у остальных сайтов `user1`;
- добавляет в `authorized_keys` пользователя `user1` отдельный ключ для GitHub Actions, ограниченный `rrsync` этой папкой (без shell и доступа к другим путям); резервная копия `authorized_keys` сохраняется;
- записывает секреты репозитория `DEPLOY_SSH_KEY`, `DEPLOY_HOST`, `DEPLOY_USER`, `DEPLOY_KNOWN_HOSTS`.

Нужны SSH-доступ к `user1@fp.cloud28.umolab.ru` и `gh`, авторизованный в репозитории.

Ключ подписи манифеста обновлений — секрет `MANIFEST_SIGNING_KEY`: PEM, ECDSA P-256. Публичная половина лежит в `agent/build/manifest-public-key.txt` и зашита в агента. Без секрета релиз не соберётся: `publish.ps1 -SignManifest` падает. Резервную копию приватного ключа храните вне репозитория, например в менеджере паролей. Если ключ потерян, нужен новый: его публичную половину добавляют в `manifest-public-key.txt` и выпускают с ней агента. Версии со старым ключом тогда не смогут обновиться сами, только вручную.

Отозвать доступ: удалить строку `github-actions device-check deploy` из `~/.ssh/authorized_keys` на сервере.

## Рекомендуется в FASTPANEL

- Включить редирект HTTP → HTTPS для `device-check.umolab.ru`. Агент принимает оба адреса, но https надёжнее.

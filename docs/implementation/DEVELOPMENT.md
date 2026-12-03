# Community OS — Development workflow

**Статус:** Baseline / Действует

## 1. Documentation First

Accepted architecture и [Implementation Baseline](IMPLEMENTATION_BASELINE.md) являются source of truth для реализации. Код не принимает молча решения, оставленные документацией открытыми, и не переопределяет domain terminology удобными framework concepts.

Обычный task flow:

```text
business requirement
→ accepted architecture / explicit implementation baseline
→ scoped implementation task and acceptance criteria
→ AI-assisted test design и анализ покрытия
→ implementation
→ build and applicable tests
→ complete diff/review
→ Pull Request
→ merge only after explicit authorization
```

Если implementation pressure выявляет конфликт или новый cross-cutting architectural choice, работа останавливается до явного документационного решения.

## 2. Требования к implementation task

Task указывает:

- source requirement и applicable ADR/baseline sections;
- точный scope и files/components in scope;
- acceptance criteria и expected observable behavior;
- applicable test guarantees и прослеживаемость requirement → scenario → test / accepted deferment;
- explicit deferrals и prohibited changes.

Unrelated cleanup не включается в task/commit/PR. Чужие или неожиданные local changes не уничтожаются и не скрываются.

## 3. Architecture enforcement

Architecture violations нельзя обходить ради прохождения теста или быстрого feature delivery. Tests/mocks не могут подменять PostgreSQL/RLS, authorization, durable-work или integration guarantees, которые они фактически не проверяют.

Critical objective boundaries становятся machine-checkable там, где это возможно: module dependencies, forbidden references, host composition, migrations/runtime privileges, tenant context, API contracts и relevant test suites.

## 4. AI-assisted development

AI-assisted development и AI coding agents допустимы как инструменты реализации и review. Business/owner decisions, acceptance архитектуры, security exceptions и merge authorization не делегируются автоматически AI.

Generated implementation проходит те же compiler, formatting, static, architecture, test, diff и review gates, что и human-written code. Проект не зависит от конкретного AI product или provider.

Для изменений с применимыми требованиями используется [AI-assisted Test Design](AI_ASSISTED_TEST_DESIGN.md): анализ нормативных источников до реализации, выявление пробелов, подготовка сценариев и матрицы покрытия, генерация тестов при наличии реализованного поведения. ИИ не утверждает ожидаемый предметный результат, не подменяет review и не исправляет assertions/пропуски тестов только ради зелёного CI. Принятые автоматические тесты запускаются воспроизводимо без зависимости от ИИ во время CI.

Для существенных предметных и архитектурных изменений применяется процесс [Independent Multi-Review](../process/INDEPENDENT_MULTI_REVIEW.md): независимые рецензенты работают с одним замороженным review package, а их выводы проходят отдельный синтез и сверку с repository source of truth.

### Подтверждение решений в архитектурном диалоге

Правило работы с владельцем, согласовано 03.12.2026. При последовательном согласовании предметных и архитектурных решений ChatGPT формулирует конкретный вопрос, варианты и обоснованную рекомендацию. Если интерфейс чата поддерживает интерактивные кнопки, после рекомендуемого варианта добавляется кнопка «Принять рекомендованный вариант» (или более точная краткая формулировка). Нажатие отправляет в чат явное подтверждение конкретного решения с его идентификатором и выбранным вариантом; не заменять подтверждение молчанием, предположением или выбором по умолчанию. При отсутствии такой возможности сохраняется обычный текстовый ответ. Пользователь может отклонить предложение или уточнить его обычным сообщением.

Кнопка не заменяет проверку актуальных документов, отдельное согласование программной реализации или разрешение на merge, не запускает внешние действия без отдельного подтверждения соответствующего действия. После подтверждения ChatGPT фиксирует принятое решение в проектной документации и проверяет результат. Применять правило именно в диалогах планирования предметной области и архитектуры; не добавлять лишние кнопки к обычным информационным ответам.

## 5. Reproducibility и data safety

Local и CI workflows должны использовать один reproducible set of build/test commands. Для .NET baseline standard entry points — `dotnet build` и `dotnet test`; Application Bootstrap фиксирует необходимые toolchain/package/image pins в repository configuration.

Secrets, production credentials и real personal data запрещены в tests, fixtures, examples, logs и documentation. Используются synthetic/minimized data и controlled external sandboxes.

## 6. Git/PR discipline

Применяется root [AGENTS.md](../../AGENTS.md): clean baseline, task branch, complete diff review, task-only commit, normal push и PR в `main`. Merge, force push, history rewrite и branch deletion выполняются только в пределах явно разрешённой policy.

### Проверка выделенной рабочей копии

Перед изменениями выполните команды в выделенной рабочей копии. Сравните корень, ветку и полный SHA `HEAD` с ожидаемыми значениями. Если корень отличается, остановитесь и сверьте выбранную рабочую копию. Сохраняйте чужие изменения.

```text
git rev-parse --show-toplevel
git branch --show-current
git rev-parse HEAD
git status --short
git diff --cached
git diff
```

`git diff --cached` показывает подготовленные к коммиту изменения, а `git diff` показывает разницу между рабочей копией и индексом для отслеживаемых файлов. Неотслеживаемые файлы видны в `git status --short`.

Если `rg` недоступен, найдите документ по имени среди путей в индексе. В PowerShell выполните следующую команду.

```powershell
git ls-files | Select-String -Pattern '(^|/)DEVELOPMENT\.md$'
```

Чтобы проверить наличие документа в дереве конкретного коммита, подставьте полный согласованный SHA и путь от корня репозитория. В примере `$sha` получает полный SHA текущего `HEAD` после его сверки.

```powershell
$sha = git rev-parse HEAD
git cat-file -e "${sha}:docs/implementation/DEVELOPMENT.md"
```

`git ls-files` ищет среди файлов, отслеживаемых в текущем индексе. `git cat-file -e` проверяет путь в дереве указанного коммита и при успехе завершается с кодом `0` без вывода.

## 7. Первый implementation increment

Первый code-producing increment — ограниченный **Application Bootstrap** согласно [B4](IMPLEMENTATION_BASELINE.md#b4-первый-application-bootstrap), не business vertical slice. Он создаёт только согласованные hosts, Community Functional Module и architecture/integration test boundaries; business functionality, domain schema и reliable-work engine в него не входят.

**Актуализация на 10.11.2026:** перечисленные компоненты каркаса уже представлены в репозитории, но сборка и PostgreSQL integration smoke test должны быть отдельно подтверждены запуском в подходящем окружении. После этого разработка переходит к небольшим функциональным частям первого финансово-ресурсного внедрения согласно [PILOT_FINANCE_FIRST_ROADMAP.md](PILOT_FINANCE_FIRST_ROADMAP.md); первой предпосылке посвящена [задача I-0](https://github.com/OpenCommunitySuite/community-os/issues/85). Этот порядок не отменяет Documentation First и применимые критерии реализации/тестирования.


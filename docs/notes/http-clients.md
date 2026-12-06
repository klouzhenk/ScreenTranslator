# Нотатки: HTTP-клієнти

Як правильно використовувати `HttpClient` у .NET, навіщо існує `IHttpClientFactory` і чому у ScreenTranslator без нього.

## Дві проблеми `HttpClient`

Чистий `new HttpClient()` для кожного запиту — класична пастка. Є два окремі баги, і патерн використання має вирішувати обидва одночасно.

### 1. Socket exhaustion
Після `HttpClient.Dispose()` TCP-з'єднання **не закривається одразу** — переходить у стан `TIME_WAIT` і висить там ~2 хвилини. Це вимога TCP-протоколу, щоб ловити запізнілі пакети від попередньої сесії і не плутати їх з новою на тому ж порту.

Весь цей час *ephemeral port* на клієнтській машині зайнятий. Windows дає ~16k ephemeral-портів (діапазон 49152-65535). При частих запитах з коротким інтервалом можна вичерпати всі → `SocketException` типу `An attempt was made to access a socket in a way forbidden by its access permissions`.

Життя ephemeral-порту клієнта — TCP-обмін і стани порту в часі:

```mermaid
sequenceDiagram
    participant C as Клієнт (port 51234)
    participant S as Сервер

    Note over C: t=0.0s · ACTIVE
    C->>S: SYN
    S->>C: SYN/ACK
    C->>S: ACK
    C->>S: HTTP запит
    S->>C: HTTP відповідь
    Note over C: t=0.5s · close
    C->>S: FIN
    S->>C: ACK
    Note over C: t=0.6s · TIME_WAIT (~2 хв)<br/>запізнілі пакети не потраплять<br/>у нове з'єднання на цьому порту
    Note over C: t=120.6s · FREE
```

Тобто порт реально вільний тільки через ~2 хв після закриття. Якщо робиш 500 запитів за хвилину з новим `HttpClient()` кожного разу — і при цьому не переиспользуєш з'єднання — ти викличеш 500 портів у стан `TIME_WAIT` одночасно. Ще хвилина такого темпу — і ephemeral-пул порожній.

### 2. DNS cache назавжди
Протилежна стратегія — тримати один `HttpClient` як singleton. Socket exhaustion зникає (connection pool всередині переиспользує з'єднання), але з'являється інший баг: `HttpClient` резолвить DNS *один раз* на першому запиті і закешовує назавжди. Коли endpoint змінить IP (деплой, blue-green, failover у хмарі) — застрягнеш на старій адресі, доки процес не перезапустиш.

### Матриця підходів

| Підхід | Socket exhaustion | DNS cache |
|---|---|---|
| `new HttpClient()` на кожен запит | ❌ | ✓ (фіксує, бо щоразу новий) |
| Singleton `HttpClient` | ✓ | ❌ |
| `IHttpClientFactory` | ✓ | ✓ |
| Singleton `HttpClient` + `SocketsHttpHandler.PooledConnectionLifetime` | ✓ | ✓ (рішення для .NET Core 2.1+, альтернатива фабриці) |

## Socket exhaustion — хто бачить

**На твоїй (клієнтській) стороні, не на боці сервера.** Сервер бачить лише HTTP-запити, йому байдуже, скільки сокетів у тебе зайнято локально. Операційна система відмовляє у відкритті нового з'єднання, бо немає вільних вихідних портів.

Не плутати з rate limiting:

| | Socket exhaustion | Rate limiting |
|---|---|---|
| Хто бачить | Твоя ОС | Сервер (той, кого ти просиш) |
| Коли спрацьовує | Багато нових з'єднань з короткого інтервалу (`new HttpClient()`) | Багато запитів з твого IP/API-ключа |
| Як виглядає | `SocketException` | HTTP 429 Too Many Requests |
| Лікується | Переиспользувати `HttpClient` / handler | Темп, exponential backoff, Polly circuit breaker |

## `IHttpClientFactory` — як працює

Пул `HttpMessageHandler`'ів з ротацією. На кожен виклик `CreateClient()` ти отримуєш «свіжий» `HttpClient` (дешева оболонка), але всередині handler перевикористовується. Lifetime handler-а за замовчуванням 2 хвилини: через цей час створюється новий handler з новим DNS resolve, старий йде на GC після того, як останнє посилання зникне.

```mermaid
flowchart LR
    subgraph F["IHttpClientFactory · у кожен момент активний один handler"]
        A["<b>Handler A</b><br/>t = 0–120s<br/>DNS: 1.2.3<br/>TCP conn pool"]
        B["<b>Handler B</b><br/>t = 120–240s<br/>DNS: 1.2.3<br/>TCP conn pool"]
        C["<b>Handler C</b><br/>t = 240–360s<br/>DNS: 5.6.7<br/>TCP conn pool"]
        A --> B --> C
    end
    CC(["CreateClient()<br/>легка оболонка над<br/>поточним активним handler-ом"]) --> C
    DNS{{"новий DNS!"}} -.-> C

    classDef active fill:#E1F5EE,stroke:#0F6E56,color:#085041
    classDef warn fill:#FAEEDA,stroke:#BA7517,color:#633806
    class C active
    class DNS warn
```

Старий handler не зникає одразу коли спливає lifetime — він лишається, доки на нього є HttpClient-посилання, щоб уже запущені запити добігли. Потім GC.

Результат: обидва баги закриті одночасно — переиспользування connection pool (socket exhaustion ніколи), і ротація handler-ів (DNS cache ніколи не старіє більше ніж на 2 хв).

Пакет: `Microsoft.Extensions.Http` (входить у `Microsoft.Extensions.Hosting`).

## Типовий паттерн ASP.NET / Blazor Server

```csharp
builder.Services.AddHttpClient<WeatherApiClient>(c =>
{
    c.BaseAddress = new Uri("https://api.example.com");
    c.Timeout = TimeSpan.FromSeconds(10);
});
```

У компоненті / сервісі:
```csharp
@inject WeatherApiClient Weather
```

Бонусом — Polly для retry на 429/503:
```csharp
builder.Services.AddHttpClient<WeatherApiClient>(...)
    .AddTransientHttpErrorPolicy(p =>
        p.WaitAndRetryAsync(3, i => TimeSpan.FromSeconds(Math.Pow(2, i))));
```

## Blazor Server vs WebAssembly

- **Blazor Server:** код виконує сервер, усі HTTP-запити йдуть з одного процесу, з одного IP, з одного пулу ephemeral-портів. 10 юзерів заходять на головну → 10+ вихідних запитів з однієї машини. Тут `IHttpClientFactory` — не стильова декорація, а необхідність.
- **Blazor WebAssembly:** код у браузері юзера, кожен запит з його машини, з його пулу портів. Socket exhaustion окремо для кожного користувача, але на нормальних обсягах неактуальне.

```mermaid
flowchart LR
    subgraph BServer["Blazor Server"]
        direction TB
        U1S["User 1"]
        U2S["User 2"]
        U3S["User 3"]
        Srv["Server process<br/>ОДИН IP<br/>ОДИН пул портів"]
        ApiS["External API"]
        U1S -.SignalR.-> Srv
        U2S -.SignalR.-> Srv
        U3S -.SignalR.-> Srv
        Srv ==HTTP==> ApiS
    end
    subgraph BWasm["Blazor WebAssembly"]
        direction TB
        U1W["User 1<br/>own IP, own ports"]
        U2W["User 2<br/>own IP, own ports"]
        U3W["User 3<br/>own IP, own ports"]
        ApiW["External API"]
        U1W ==HTTP==> ApiW
        U2W ==HTTP==> ApiW
        U3W ==HTTP==> ApiW
    end

    classDef shared fill:#FAEEDA,stroke:#BA7517,color:#633806
    classDef isolated fill:#E1F5EE,stroke:#0F6E56,color:#085041
    class Srv shared
    class U1W,U2W,U3W isolated
```

Ще одна різниця: у WASM Blazor-компонент працює в пісочниці браузера, тому HTTP робиться через `fetch` API. `HttpClient` у WASM — тонка обгортка над browser `fetch`, підходи `new HttpClient()` vs `IHttpClientFactory` там менше важать, бо низький рівень контролює браузер, не твій код.

## Скільки з'єднань реально відкривається

Одночасні запити до одного API через singleton `HttpClient` **не** дають по одному TCP-з'єднанню на кожен запит. Усередині handler-а є connection pool з лімітом `MaxConnectionsPerServer` (default ~10 для одного host-а в .NET). Запити переиспользують вже відкриті або чекають. Для 10 паралельних юзерів з одним endpoint — приблизно 10 persistent connections, і наступні запити тих самих юзерів перевикористовують уже відкриті.

## Коли НЕ треба додавати фабрику

- Застосунок робить рідкі запити (раз на хвилини).
- Використовується SDK, який сам обертає HTTP (DeepL.net, Octokit, Refit-клієнт) — він тримає свій `HttpClient` коректно всередині.
- Один користувач, одна машина, нема шансів накопичити `TIME_WAIT`.

У ScreenTranslator усі три умови справджуються: один користувач, запит раз на кілька хвилин, і `DeepLClient` всередині керує `HttpClient` як singleton. Додавання фабрики було б +10 рядків wiring, DI-граф складніший, читач коду думає «а навіщо?» — без будь-якої зміни в поведінці. Класичний YAGNI. Деталі рішення — в `decisions.md`.

## Якщо все ж треба передати власний HTTP-клієнт у DeepL

DeepL .NET SDK дозволяє це через `DeepLClientOptions.ClientFactory`. Приблизно:
```csharp
services.AddHttpClient("deepl");
services.AddSingleton<DeepLClient>(sp =>
{
    var factory = sp.GetRequiredService<IHttpClientFactory>();
    return new DeepLClient(apiKey, new DeepLClientOptions
    {
        ClientFactory = () => new HttpClientAndDisposeFlag
        {
            HttpClient = factory.CreateClient("deepl"),
            DisposeClient = false
        }
    });
});
```

Точні імена типів/властивостей звіряти з README `DeepLcom/deepl-dotnet` для актуальної версії SDK.

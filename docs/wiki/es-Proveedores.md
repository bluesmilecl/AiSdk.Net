# Proveedores

> 🇬🇧 [Read in English](Providers)

```mermaid
flowchart LR
    App["Tu código: Ai.*, agentes"] --> Reg["ProviderRegistry: ids proveedor:modelo y alias"]
    Reg --> MW["Middleware: DefaultSettings, Logging, guardrails"]
    MW --> FB{"WithFallback o registry.Fallback"}
    FB -->|"principal"| P1["Anthropic"]
    FB -.->|"si falla"| P2["OpenAI"]
    FB -.->|"si falla"| P3["Gemini, Mistral, Bedrock..."]
    P1 --> ST["Herramientas del proveedor en su servidor: búsqueda web, ejecución de código"]
```

## Middleware y registro de proveedores

```csharp
var model = AnthropicProvider.Default.Messages("claude-opus-5-5")
    .WithMiddleware(
        Middlewares.DefaultSettings(maxOutputTokens: 4000),
        Middlewares.Logging(Console.WriteLine),
        new MiGuardrailMiddleware());   // implementa ILanguageModelMiddleware

var registry = new ProviderRegistry()
    .Register(AnthropicProvider.Default)
    .Register(OpenAIProvider.Default)
    .Alias("rapido", "anthropic:claude-haiku-5-5");

var m = registry.LanguageModel("openai:gpt-5");
```

## Herramientas del proveedor y fuentes

Las ejecuta el proveedor en su servidor y los resultados llegan en la misma respuesta. El bucle no las
ejecuta localmente; las llamadas y resultados quedan en `result.Steps` con `ProviderExecuted = true`.

```csharp
// Claude
var result = await Ai.GenerateTextAsync(new GenerateTextOptions
{
    Model = anthropic.Messages("claude-opus-5-5"),
    Prompt = "¿Qué novedades trae .NET 10?",
    Tools = [AnthropicTools.WebSearch(maxUses: 3, allowedDomains: ["learn.microsoft.com"]), AnthropicTools.WebFetch()],
});

// OpenAI (API Responses)
var result2 = await Ai.GenerateTextAsync(new GenerateTextOptions
{
    Model = openai.Responses("gpt-5"),
    Prompt = "...",
    Tools = [OpenAITools.WebSearch(searchContextSize: "medium"), OpenAITools.CodeInterpreter()],
});

foreach (var source in result.Sources)
    Console.WriteLine($"{source.Title}: {source.Url}");
```

Disponibles: `AnthropicTools.WebSearch`, `WebFetch`, `CodeExecution`, `ServerTool(type, name)`;
`OpenAITools.WebSearch`, `CodeInterpreter`, `FileSearch`, `ServerTool(type, name)`. Con Claude, cuando la
API responde `pause_turn` (una herramienta de servidor necesita más tiempo), el proveedor continúa el turno
automáticamente. Las fuentes llegan al frontend como partes `source-url` del protocolo de `useChat`.

## Más proveedores

```csharp
var gemini  = GoogleProvider.Default.Gemini("gemini-2.5-flash");            // GEMINI_API_KEY
var mistral = MistralProvider.Default.Chat("mistral-large-latest");         // MISTRAL_API_KEY
var nova    = BedrockProvider.Default.Converse("amazon.nova-pro-v1:0");     // AWS_REGION + AWS_BEARER_TOKEN_BEDROCK o credenciales de AWS
var claudeBedrock = new BedrockProvider(o => { o.Region = "us-east-1"; o.CredentialsProvider = MisCredencialesAsync; })
    .Converse("us.anthropic.claude-sonnet-4-5-20250929-v1:0");

Tools = [GoogleTools.GoogleSearch(), GoogleTools.CodeExecution(), GoogleTools.UrlContext()];
ProviderOptions = GoogleOptions.Create(thinkingBudget: 2048, includeThoughts: true);

var image = await Ai.GenerateImageAsync(new() { Model = GoogleProvider.Default.Image("imagen-4.0-generate-001"), Prompt = "...", AspectRatio = "16:9" });
```

## Amazon Bedrock

```csharp
var bedrock = new BedrockProvider(o => o.Region = "us-east-1");   // o BedrockProvider.Default con AWS_REGION
var claude = bedrock.Converse("us.anthropic.claude-opus-5-5");
```

Bedrock firma las peticiones con AWS SigV4 (o usa la API key de Bedrock) y lee el formato binario
`event-stream` en streaming, sin depender del SDK de AWS. `Converse` llega a todos los modelos de chat
de Bedrock (Claude, Nova, Llama, Mistral…) con una sola API.

**El prompt caching en Bedrock** se activa explícitamente: con
`BedrockProviderOptions.PromptCaching = BedrockPromptCaching.Auto`, las peticiones a Converse llevan checkpoints `cachePoint` después de las definiciones de herramientas, después del prompt de sistema y al
final de los dos últimos turnos del usuario (como máximo 4, el límite de Bedrock), así los bucles de agentes y las
conversaciones largas leen su prefijo desde la caché en vez de pagarlo de nuevo en cada paso. `Auto` solo los agrega en
los modelos que los aceptan: Claude 3.5 Haiku, Claude 3.7 Sonnet y posteriores (herramientas, sistema y mensajes) y
Amazon Nova (sistema y mensajes); los demás modelos, y los ARN de perfiles de inferencia de aplicación, no llevan
ninguno, porque un checkpoint no admitido es un `ValidationException`.

```csharp
var claude = new BedrockProvider(o =>
{
    o.Region = "us-east-1";
    o.PromptCaching = BedrockPromptCaching.Auto;        // lo activa en los modelos que lo admiten
    o.PromptCacheTtl = BedrockPromptCacheTtl.OneHour;   // opcional: pausas de más de 5 minutos (Claude 4.5+, escritura al doble)
}).Converse("us.anthropic.claude-sonnet-5-5");

// Por petición: activarlo (o desactivarlo) en una llamada, o forzarlo en un ARN de perfil de inferencia.
var options = BedrockOptions.Create(promptCaching: BedrockPromptCaching.Enabled);
```

Revisa el ahorro en `result.Usage`: `CachedInputTokens` (leídos de la caché), `CacheWriteInputTokens` (escritos por
esta llamada) e `InputTokens` (el total). Bedrock ignora un checkpoint cuyo prefijo no alcanza el mínimo del modelo
(512 tokens en Claude 5.x, de 1.024 a 4.096 en modelos anteriores), así que los prompts cortos simplemente no se
guardan. La primera escritura de un prefijo cuesta 1,25x (2x con la TTL de 1 hora) y las lecturas cerca de 0,1x: la
caché se paga sola desde la segunda petición que reutiliza el prefijo.

### Opciones por petición

Todo lo que Converse acepta por petición está tipado en `BedrockRequestOptions`:

```csharp
var result = await Ai.GenerateTextAsync(new()
{
    Model = bedrock.Converse("us.anthropic.claude-opus-5-5"),
    Prompt = "...",
    ProviderOptions = BedrockOptions.Create(new BedrockRequestOptions
    {
        Thinking = BedrockThinking.Adaptive(display: "summarized"),   // BedrockThinking.Budget(4096) en Claude anteriores a 4.6
        Effort = "high",                                              // low | medium | high | xhigh | max
        Guardrail = new BedrockGuardrail { Identifier = "gr-abc123", Version = "1", Trace = "enabled" },
        ServiceTier = "priority",                                     // default | priority | flex | reserved
        Latency = "optimized",                                        // standard | optimized
        RequestMetadata = new Dictionary<string, string> { ["tenant"] = "acme" },   // queda en los logs de invocación
        DocumentCitations = true,                                     // los documentos de la petición se pueden citar
        StructuredOutput = BedrockStructuredOutput.Native,            // ver más abajo
    }),
});
```

`AnthropicBetas`, `AdditionalModelRequestFields` (por ejemplo `top_k`) y `AdditionalModelResponseFieldPaths` cubren lo que
Converse no modela. El razonamiento se envía como lo espera cada familia: `thinking` en Claude, `reasoningConfig` (con el
esfuerzo) en Amazon Nova.

**El proveedor adapta la petición a lo que acepta cada modelo** y lo avisa en `result.Warnings`, en vez de dejar que
Bedrock responda con un `ValidationException`:

| Situación | Qué se envía |
|---|---|
| `Temperature` / `TopP` en un Claude que los rechaza (Opus 4.7+, Sonnet 5+, Haiku 5+, Fable, Mythos), o mientras Claude razona | Se omiten |
| `BedrockThinking.Budget` en un modelo que solo acepta razonamiento adaptativo | `adaptive` |
| Elección de herramienta forzada (obligatoria, o una herramienta por nombre) en un modelo que la rechaza (Opus 5.5, Sonnet 5.5, Fable y Mythos 5.1+) | `auto` |
| Elección de herramienta forzada en Claude Sonnet 5, que en Bedrock razona por defecto | Se apaga el razonamiento en esa petición |

**La salida estructurada** se pide por defecto con una instrucción de sistema, que funciona con todos los modelos de
Converse. Con `BedrockStructuredOutput.Native` (por petición, o `BedrockProviderOptions.StructuredOutput` para todas) el
esquema va en `outputConfig.textFormat` y las herramientas estrictas envían `strict: true`, así el modelo solo puede
producir JSON que cumpla el esquema. Úsela solo con modelos que admiten salida estructurada en Bedrock; los demás la
rechazan.

### Imágenes, video y documentos

`ImagePart` y `FilePart` se envían como bloques `image`, `video` o `document` según su tipo de medio, desde bytes o
desde una URL `s3://` (ponga `ProviderMetadata["bedrock.bucketOwner"]` en la parte cuando el bucket es de otra cuenta).
Bedrock no descarga URL `http(s)`: descargue el archivo y pase sus bytes.

```csharp
ModelMessage.User(
    new TextPart("Resume las bases y lista sus plazos."),
    new FilePart { Url = new Uri("s3://mi-bucket/licitaciones/bases.pdf"), MediaType = "application/pdf" },
    new FilePart { Data = videoBytes, MediaType = "video/mp4" });
```

Con `DocumentCitations = true`, cada texto citado de una respuesta sin streaming trae sus citas en
`TextPart.ProviderMetadata["bedrock.citations"]`.

### Qué vuelve en la respuesta

`result.ProviderMetadata` (también en cada paso, y en streaming) trae lo que Bedrock informa además del texto:
`bedrock.stopReason` (el valor propio de Bedrock, como `guardrail_intervened` o `model_context_window_exceeded`),
`bedrock.trace` (la evaluación del guardrail y el modelo que eligió un prompt router), `bedrock.metrics` (`latencyMs`),
`bedrock.serviceTier`, `bedrock.performanceConfig`, `bedrock.cacheDetails` y
`bedrock.additionalModelResponseFields`; las constantes están en `BedrockConverseLanguageModel`.
`result.Response.Id` es el id de la petición en AWS (el que pide el soporte de AWS) y, detrás de un prompt router,
`result.Response.ModelId` es el modelo que respondió.

### Ids de modelo y perfiles de inferencia

`Converse(...)` recibe un id de modelo, un id de perfil de inferencia entre regiones (`us.`, `eu.`, `global.`…) o un ARN.
La familia se lee del id, así que la caché, el razonamiento y las adaptaciones anteriores funcionan igual a través de un
perfil de inferencia. El id o ARN de un **perfil de inferencia de aplicación** no nombra ningún modelo: declare la
familia (`BedrockProviderOptions.ModelFamily`, o `Converse(arn, BedrockModelFamily.Anthropic)`) para tener ahí prompt
caching y razonamiento. Las adaptaciones por versión necesitan un id de modelo reconocible.

### Embeddings y reranking

```csharp
var indice   = bedrock.EmbeddingModel("cohere.embed-v4:0", new BedrockEmbeddingOptions { InputType = BedrockEmbeddingInputType.Document, Dimensions = 1024 });
var busqueda = bedrock.EmbeddingModel("cohere.embed-v4:0", new BedrockEmbeddingOptions { InputType = BedrockEmbeddingInputType.Query, Dimensions = 1024 });
var titan    = bedrock.Embedding("amazon.titan-embed-text-v2:0", dimensions: 512);

var ranked = await Ai.RerankAsync(bedrock.Reranking(), "cláusulas de término", documentos, topN: 5);   // cohere.rerank-v3-5:0
```

El reranking llama a la API Rerank de `bedrock-agent-runtime` (hasta 1.000 documentos por llamada) y sirve como
`reranker` de `store.AsTool(...)` igual que cualquier otro modelo de reranking. Fírmelo con credenciales de AWS (SigV4) que permitan
`bedrock:Rerank` y `bedrock:InvokeModel`.

### Autenticación y endpoints

| Opción | Uso |
|---|---|
| `ApiKey` / `AWS_BEARER_TOKEN_BEDROCK` | API key de Bedrock (bearer token). `ApiKeyProvider` la entrega por petición cuando rota. |
| `CredentialsProvider` / `AWS_ACCESS_KEY_ID`… | SigV4. El proveedor no depende del SDK de AWS: devuelva las credenciales desde donde las resuelva (la cadena de credenciales del SDK de AWS, STS, una bóveda). |
| `BaseUrl` / `AWS_ENDPOINT_URL_BEDROCK_RUNTIME` | Un endpoint de VPC (PrivateLink) o un proxy. `AgentRuntimeBaseUrl` / `AWS_ENDPOINT_URL_BEDROCK_AGENT_RUNTIME` para el reranking. |
| `Headers` | Encabezados que se agregan a todas las peticiones; `GenerateTextOptions.Headers` los agrega por petición. |

**Claude por la API Messages de Bedrock.** Bedrock también sirve Claude con la API Messages nativa de Anthropic
(`bedrock-mantle`). Apunte `AnthropicProvider` a ese endpoint con una API key de Bedrock, o firme con `AwsSigV4Handler`:

```csharp
var claude = new AnthropicProvider(o =>
{
    o.BaseUrl = "https://bedrock-mantle.us-east-1.api.aws/anthropic/v1";
    o.ApiKey = Environment.GetEnvironmentVariable("AWS_BEARER_TOKEN_BEDROCK");
    // O con credenciales de AWS en vez de la API key:
    // o.ApiKey = "sigv4"; o.HttpClient = new HttpClient(new AwsSigV4Handler("us-east-1", "bedrock-mantle"));
})["anthropic.claude-opus-5-5"];
```

No todos los modelos ni todas las funciones de Anthropic se sirven ahí (revise la documentación de AWS; los modelos más
nuevos pueden estar solo en `bedrock-runtime`), así que Converse sigue siendo el camino que llega a todos los modelos de
Bedrock. Si el endpoint pide otra versión de la API, configure `AnthropicProviderOptions.ApiVersion`.

## Imágenes, voz y transcripción

```csharp
var image = await Ai.GenerateImageAsync(new GenerateImageOptions
{
    Model = openai.Image("gpt-image-1"), Prompt = "Un robot programando en C#", Size = "1024x1024", N = 2,
});
await image.Image.SaveAsync("robot.png");

var speech = await Ai.GenerateSpeechAsync(new GenerateSpeechOptions
{
    Model = openai.Speech("gpt-4o-mini-tts"), Text = "Hola desde .NET", Voice = "nova", Instructions = "Tono alegre",
});

var transcript = await Ai.TranscribeAsync(new TranscribeOptions
{
    Model = openai.Transcription("whisper-1"), Audio = await File.ReadAllBytesAsync("audio.mp3"), Language = "es",
});
Console.WriteLine(transcript.Text);   // y transcript.Segments con tiempos (whisper-1)
```

Las interfaces `IImageModel`, `ISpeechModel` e `ITranscriptionModel` permiten añadir otros proveedores;
el registro las resuelve con `registry.ImageModel("openai:gpt-image-1")`, etc.

## Conteo de tokens, batches y archivos

```csharp
// Tokens de entrada antes de enviar (Anthropic, OpenAI Responses, Gemini)
int tokens = await Ai.CountTokensAsync(new GenerateTextOptions { Model = model, Prompt = "...", Tools = [weather] });

// Lotes asíncronos a mitad de precio (Anthropic Message Batches u OpenAI Batch API)
IBatchClient batches = anthropic.Batches("claude-opus-5-5");     // o openai.Batches("gpt-5")
var job = await batches.CreateAsync([await options.ToBatchItemAsync("pedido-1"), ...]);
await batches.WaitForCompletionAsync(job.Id);
await foreach (var item in batches.GetResultsAsync(job.Id))
    Console.WriteLine($"{item.CustomId}: {item.Text}");

// Files API: sube una vez y referencia por id
var file = await anthropic.Files.UploadAsync(bytes, "contrato.pdf", "application/pdf");
var reply = await Ai.GenerateTextAsync(new() { Model = model, Messages = [ModelMessage.User(FilePart.FromFileId(file.Id), new TextPart("Resume"))] });

// Vector stores de OpenAI para la herramienta FileSearch
var vs = await openai.VectorStores.CreateAsync("docs");
await openai.VectorStores.UploadFileAsync(vs.Id, bytes, "guia.md", "text/markdown");
await openai.VectorStores.WaitUntilReadyAsync(vs.Id);
Tools = [OpenAITools.FileSearch([vs.Id])];
```

## 🔐 Claves, redirecciones y streams

- **Los servidores compatibles con OpenAI nunca reciben `OPENAI_API_KEY`.** La variable solo se lee implícitamente
  cuando `BaseUrl` es el endpoint oficial de OpenAI (`https://api.openai.com`). Para Ollama, Groq, OpenRouter, vLLM...
  pasa la clave o el nombre de *su* variable: `OpenAIProvider.Compatible("groq", "https://api.groq.com/openai/v1", apiKeyEnvironmentVariable: "GROQ_API_KEY")`
  o `new OpenAIProviderOptions { BaseUrl = ..., ApiKeyEnvironmentVariable = "GROQ_API_KEY" }`. Con otra `BaseUrl` y sin
  clave, la llamada falla antes de enviar nada (o va sin `Authorization` si `RequireApiKey = false`).
- **Las redirecciones no filtran claves.** El cliente compartido `ProviderHttp.DefaultClient` y los clientes que registra
  `AddAiSdk` usan `SafeRedirectHandler`: solo se siguen redirecciones en GET/HEAD, nunca de HTTPS a HTTP, y cabeceras como
  `x-api-key` o `x-goog-api-key` no se reenvían a otro origen (.NET solo quita `Authorization`). Si pasas tu propio
  `HttpClient`, créalo con `ProviderHttp.CreateDefaultHandler()` o desactiva `AllowAutoRedirect`.
- **Streams acotados.** Las líneas y eventos SSE tienen un máximo de 16 M caracteres y un stream de un modelo que no envía
  nada durante 10 minutos falla con `TimeoutException` (que se reintenta si aún no se emitió nada); ajústalo con
  `ProviderHttp.ModelStreamOptions`. Los keep-alive de texto (`data: ping`) y un último evento cortado por la conexión se
  ignoran; un evento completo con JSON inválido falla con un error claro. Bedrock rechaza mensajes `event-stream` de más
  de 16 MB.
- **Se respeta Retry-After.** Un `Retry-After` en el pasado reintenta de inmediato; hasta `MaxRetryAfter` (60 s por
  defecto) el SDK espera exactamente lo que pidió el servidor; si pide más, no reintenta antes de tiempo y lanza
  `ApiCallException` con `RetryAfter` para que lo reprogrames.
- **Los alias del registro** que forman un ciclo (`a → b → a`) fallan con un error claro en vez de desbordar la pila.

## Notas sobre proveedores

**Anthropic (Claude)**
- `AnthropicOptions.Create(effort, thinkingDisplay, cacheControl, betas, refusalFallback)` genera las opciones
  más usadas (`output_config.effort`, `thinking: {type: "adaptive"}`, caché automático, `fallbacks: "default"`).
- Los bloques de razonamiento se conservan con su firma (`ProviderMetadata["anthropic.signature"]`) y se
  reenvían sin cambios en los turnos siguientes.
- Los modelos Claude recientes rechazan `Temperature`/`TopP`/`TopK` y el `ToolChoice` forzado
  (`Required`/`Tool`); usa `ToolChoice.Auto` y controla el esfuerzo con `effort`.
- Con streaming se envía `eager_input_streaming: true` en las herramientas (configurable con
  `AnthropicProviderOptions.EagerInputStreaming`).

**OpenAI y compatibles**
- `openai.Responses("gpt-5")` usa la API Responses (recomendada): herramientas de servidor, resúmenes de
  razonamiento y citas. `openai.Chat(...)` usa Chat Completions, que es lo que implementan los servidores
  compatibles. `registry.LanguageModel("openai:...")` elige Responses para OpenAI y Chat para servidores compatibles.
- `OpenAIOptions.Create(reasoningEffort, reasoningSummary, store, parallelToolCalls, serviceTier, user)`;
  con `store: false` se pide el razonamiento cifrado para reenviarlo en los turnos siguientes.
- `ProviderOptions["openai"]` se fusiona en el cuerpo de la petición.
- `UseLegacyMaxTokens = true` para servidores que solo aceptan `max_tokens`.

**Google Gemini**
- Las firmas de razonamiento (`thoughtSignature`) se conservan y reenvían junto a las llamadas a funciones.
- La salida estructurada usa `responseJsonSchema`; las herramientas usan `parametersJsonSchema`.
- `GoogleOptions.Create(thinkingBudget, includeThoughts, thinkingLevel, safetySettings)`.

**Mistral**: `max_tokens`, `random_seed`, `tool_choice: "any"` y los bloques `thinking` de Magistral se manejan automáticamente.

**Amazon Bedrock**: ver [Amazon Bedrock](#amazon-bedrock). La salida estructurada se pide por defecto con una
instrucción de sistema (funciona con todos los modelos de Converse) y de forma nativa con
`BedrockStructuredOutput.Native`. Lo que vaya en `ProviderOptions["bedrock"]` se mezcla en la petición a Converse.

> [!TIP]
> Cualquier opción específica de un proveedor puede pasarse con `ProviderOptions`, que se fusiona
> (en profundidad) con el cuerpo JSON de la petición.

---

**Siguiente:** [ASP.NET Core y useChat](es-ASP.NET-Core-y-useChat) ➡️

# Local LLM Endpoint for Silverpine

Version 1.0.1 for Silverpine 1.7.3 and BepInEx 5.

With Silverpine closed, extract the [release ZIP](https://github.com/Silverpine-Modding/Silverpine-Saelac-LocalLLMEndpoint/releases/latest) into the folder containing `Silverpine.exe`. For a manual installation, put `LocalLLMEndpoint.dll` in `BepInEx/plugins/LocalLLMEndpoint/`.

## Choose a local model

Start your local server, then open **Settings → AI Processing → Local LLM**. Choose a service, enter its port, and select a chat model from the dropdown. **Refresh** asks the server for its current list. **Apply** remembers the model and port for that service. Silverpine also offers **Use Local LLM** in its first-time AI setup. Follow the game's restart prompt when changing processing modes during play.

If your saved model disappears, the startup picker shows the available replacements. Choose one or select **Play without AI** for this session. When applying Ollama settings, Silverpine checks that the host can open the selected model before it releases the current one.

| Service | Default port | Model selection and context |
| --- | ---: | --- |
| KoboldCpp | 5001 | Lists the served model or switchable admin configurations. Chat uses the server's chat template, grammar and request context limit. Start the host with a large enough context window. Silverpine's bundled GPU server uses port 5003. |
| Ollama | 11434 | Lists installed models from `/api/tags`. Each native `/api/chat` request sends the game context in `options.num_ctx` and its output limit in `options.num_predict`. |
| LM Studio | 1234 | Lists text models from the native v1 catalog. Loads the selected model with `context_length`, then sends chat completions to its returned instance ID. A running instance can be reused. |

**Adaptive LLM Context** is optional. The plugin reads Silverpine's effective context on each generation. Changes to the game's pruning thresholds apply immediately. LM Studio reloads an instance originally loaded by the plugin when its context changes. For an instance already running before Silverpine connected, adjust its allocation in LM Studio. Older LM Studio servers with only the OpenAI-compatible API use the context configured in the host.

When switching service, model or port, the plugin finishes pending generation and releases the previous model before generating with the new selection. Ollama receives `keep_alive: 0`. LM Studio receives an unload request for the exact instance ID, including an instance you preloaded. If the host refuses the unload, the previous local selection stays active. At game exit the plugin allows up to four seconds for the host to confirm release.

For automatic KoboldCpp unloading, enable **Model Administration** and configure an admin directory. If the host requires an admin password, enter it in the plugin's BepInEx configuration under **KoboldCpp → Admin password**. An unmanaged KoboldCpp server or a legacy LM Studio instance may need to be unloaded or stopped manually before switching.

Build with `dotnet build LocalLLMEndpoint.csproj -c Release` from this directory. The build installs the DLL into `BepInEx/plugins/LocalLLMEndpoint`. The plugin stores settings in `BepInEx/config/saelac.silverpine.localllmendpoint.cfg`. Run the game once to create it.

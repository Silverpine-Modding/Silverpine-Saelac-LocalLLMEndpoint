# Local LLM Endpoint for Silverpine

Version 1.3.2 for Silverpine 1.7.3 and BepInEx 5.

Close Silverpine before installing. **Upgrading from the two-DLL release?** Remove the old `LocalLLMEndpoint.Tools.dll` from `BepInEx/plugins/LocalLLMEndpoint/`. Keep the files in `BepInEx/config/` to preserve your settings and dialogue profiles.

Extract the [release ZIP](https://github.com/Silverpine-Modding/Silverpine-Saelac-LocalLLMEndpoint/releases/latest) into the folder containing `Silverpine.exe`, or place just `LocalLLMEndpoint.dll` in `BepInEx/plugins/LocalLLMEndpoint/`. This one plugin includes **Local LLM Extras**. Install [Modding Tools](https://github.com/Silverpine-Modding/Silverpine-Saelac-Modding-Tools/releases/latest) 1.9.3 or newer to enable its menus. Without that framework the endpoint still works and saved extras stay inactive.

## Choose a local model

Start your local server, then open **Settings → AI Processing → Local LLM**. Choose a service, enter its port, and select a chat model from the dropdown. **Refresh** asks the server for its current list. **Apply** remembers the model and port for that service. Silverpine also offers **Use Local LLM** in its first-time AI setup. Follow the game's restart prompt when changing processing modes during play.

If your saved model disappears, the startup picker shows the available replacements. Choose one or select **Play without AI** for this session. When applying Ollama settings, Silverpine checks that the host can open the selected model before it releases the current one.

| Service | Default port | Model selection and context |
| --- | ---: | --- |
| KoboldCpp | 5001 | Lists the served model or switchable admin configurations. Chat uses the server's chat template, grammar and request context limit. Start the host with a large enough context window. Silverpine's bundled GPU server uses port 5003. |
| Ollama | 11434 | Lists installed models from `/api/tags`. Each native `/api/chat` request sends the game context in `options.num_ctx` and its output limit in `options.num_predict`. |
| LM Studio | 1234 | Lists text models from the native v1 catalog. Loads the selected model with `context_length`, then sends chat completions to its returned instance ID. A running instance can be reused. |
| Strata | 47831 | Strata Desktop lists ready installations and running models. Enter the port shown by Desktop if it differs. For a standalone Strata server, enter its serving port (usually 8080). Its dropdown shows the model that server provides. |
| Unsloth Studio | 8888 | Lists local chat models from `/v1/models`, including available quantizations. Loads the selected variant with `max_seq_length` and sends chat requests to its public model ID. |

## Connect Strata or Unsloth Studio

1. Open the host and make sure the model you want is installed locally. For Unsloth Studio, open **Settings → API** and create a key with **Full access** if the server requires authentication. An inference-only key cannot load or unload models.
2. In Silverpine, choose the service and set its port before entering the API key. Leave the key blank when the host allows local access without one. The game masks the field, but **Apply saves the key in plain text** in `BepInEx/config/saelac.silverpine.localllmendpoint.cfg`. Keep that file private. Changing the port clears the draft key so it won't be sent to a different server.
3. Click **Refresh**, choose a model and click **Apply**. Refreshing the list does not load weights. The first generation can take longer while the host starts the model. If a different model occupies Unsloth Studio, unload it there first.

## Local LLM Extras

For NPC dialogue, the plugin joins an opening action and the following spoken line into one paragraph, even when the model leaves blank lines between them. This works across all five hosts, including streamed Unsloth replies. Speaker boundaries and the original stop rules for commands and structured responses remain in place.

Open **Modding Tools → Local LLM Extras** from the main menu, or **Inventory → Mods → Local LLM Extras** while playing. Select a service to edit its last applied model. To choose another model, use **Settings → AI Processing → Local LLM** first. Opening the tool and switching between its tabs do not load models or change the active host.

- **Custom system prompt** works with all five services. Type or paste instructions for NPC dialogue. **Prepend** places the text before the game's opening system message. **Append** puts it after that message. If the game has no opening system message, the plugin creates one. **Disabled** retains the text without sending it. The plugin does not import prompts from the host's chat UI.
- **Unsloth web search** lets a compatible model request a search or open a URL. The server and key must support search. Queries can include dialogue details and leave your computer. Searches may delay replies. The plugin requests no other tools and keeps MCP off.
- **Apply** saves the changes for the displayed service and model, effective on the next NPC reply. **Revert** restores the saved values. **Reset to defaults** clears the draft and turns both options off. Click **Apply** to save the reset. Closing the window discards unsaved edits.

Both features start disabled. They apply only to requests Silverpine marks as NPC dialogue without a response grammar. Other requests, including gameplay commands, keep their original instructions and have web search disabled. Settings are stored locally in plain text in `BepInEx/config/saelac.silverpine.localllmendpoint.dialogue.json`. Keep prompts short enough to leave space for conversation history.

### Review searches during dialogue

Select **Unsloth Studio → Ask every time → Apply** to see the exact query or URL when the model requests web access. Choose **Allow once** to approve that single request or **Deny** to refuse it. A second search or URL needs a separate decision, even within one reply. Escape, a closed prompt and 90 seconds without a decision count as denial. A reply that needs no web access skips the prompt.

**Off** prevents web tool requests. **Always allow** lets Studio run web searches for this model without asking. Older profiles with search enabled open in **Ask every time** mode. Older disabled profiles stay off.

Ask mode uses Unsloth Studio's streaming tool approvals. It requires support for `permission_mode=ask`, the `X-Unsloth-Events` stream and `/api/inference/tool-confirm`. If the server rejects a confirmation, Silverpine does not retry in automatic mode. The plugin denies unsupported calls such as batches of image searches, unrecognized arguments or a query over 2,048 characters.

## Context and VRAM

**Adaptive LLM Context** is optional. The plugin reads Silverpine's effective context on each generation. Changes to the game's history pruning thresholds apply immediately. LM Studio and Unsloth Studio reload models started by the plugin when their allocation needs to change. For a model already running when Silverpine connected, adjust its allocation in the host. Strata and older LM Studio servers with only the OpenAI-compatible API manage their own context windows. Set the game's budget within the host's window.

When switching service, model or port, the plugin finishes pending generation and releases the previous model before generating with the new selection. This includes a model you preloaded and then used in Silverpine. Ollama receives `keep_alive: 0`. LM Studio and Strata Desktop receive an unload request for the specific running instance. Standalone Strata uses `/v1/unload`. Unsloth Studio uses `/api/inference/unload`, then the plugin verifies that the model is no longer loaded. If the host refuses the unload, the previous local selection stays active. At game exit the plugin allows up to four seconds for the host to confirm release.

For automatic KoboldCpp unloading, enable **Model Administration** and configure an admin directory. If the host requires an admin password, enter it in the plugin's BepInEx configuration under **KoboldCpp → Admin password**. An unmanaged KoboldCpp server or a legacy LM Studio instance may need to be unloaded or stopped manually before switching.

## Build and test

Building from source requires Modding Tools and its bundled Newtonsoft.Json in `BepInEx/plugins/ModdingTools/`. With Silverpine closed, run `dotnet build LocalLLMEndpoint.csproj -c Release` from this directory. The build installs `LocalLLMEndpoint.dll` into `BepInEx/plugins/LocalLLMEndpoint/`. Run the game once to create its configuration.

For an isolated integration test, build `dotnet build Tests/RuntimeProbe.csproj -c Release`, then run `python Tests/run_probe.py`. The probe starts Silverpine in batch mode with temporary settings and simulated loopback servers. It checks the single plugin registration, both Modding Tools menus, prompt placement and persistence, search decisions, provider menus, model discovery, key changes, context changes, dialogue and unloading without loading model weights or performing searches. Pass `--preview` to render the windows, check dropdown text and input selection, and save screenshots in the test directory. Pass `--standalone` to test startup and model recovery without Modding Tools.

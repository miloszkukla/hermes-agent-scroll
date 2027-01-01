# Favorite models in the desktop app

Open the **model selector** in an idle private chat, or enter `/model`. Choose **Favorites** next to the model ID. The picker puts the IDs you starred on this provider first. It also shows the ID in the form, the profile default and your saved manual IDs. Use [model filters](ModelVisibility.md) to choose which catalog entries appear. Each ID appears once.

![Filtering starred models in a private chat](images/favorites-list.png)

## Keep a shortlist

1. To add a model you know, enter its complete ID in **Model ID** before opening **Favorites**. To discover models, choose **Load models** inside the favorites window. Only that button in this window makes a provider request.
2. Select the star next to a model to add or remove it. You can also **Shift+click** the model name, or use the arrow keys in the filter and press **Shift+Enter** on the highlighted model.
3. Type part of a name in **Filter models**, or check **Favorites only**. Filtering ignores case. The saved ID preserves its spelling and case.

Stars save immediately, including when you cancel the picker. They leave the chat, draft, reasoning choice, speed selection and default model unchanged. Stars appear in the order you added them. Removing a star and adding it again moves it to the end. You can remove a favorite even if the provider is offline or no longer lists that model.

## Use a favorite

From the chat's model selector, highlight an ID and choose **Review for this chat**. From `/model`, choose **Select** to fill the model field, choose an optional reasoning level, then choose **Review**. Check the provider destination, model ID and possible charges. Use **Apply to this chat** to confirm. A separate send is required to contact the model.

The [conversation model rules](ModelOptions.md) still apply. A provider change can expose prior messages, files and tool results to the new destination on the next send. Canceling the review leaves the model unchanged. Applying a model clears previous speed and reasoning choices. The provider determines availability and charges.

## Scope and storage

Favorites belong to one local profile and one configured route. The route includes the API protocol, full provider base URL including the path, and key variable name. Rotating a key in the same variable leaves this route intact. Switching providers hides the other provider's favorites until you return to its route. Copying the preference file to a differently named or located profile won't transfer the stars.

Finish setup first. The feature requires a saved provider with a configured model and available credentials when required. An unsaved provider override, managed GGUF server, connected owner or API-managed chat cannot use it. Resolve held input before changing a conversation model. In the main selector, leave **Set as the default for new chats** unchecked to use favorites.

The profile's `favorite-models.json` holds up to 256 ordered route fingerprints and model IDs. The file contains no provider URLs, key variable names, keys or chat text. Model IDs are visible to anyone who can read the profile. Use non-sensitive IDs only. Hermes checks the format and rejects recognizable credentials and known profile secrets. An unreadable or damaged list leaves manual selection available. If settings change while the picker is open, close it and review the current profile before trying again.

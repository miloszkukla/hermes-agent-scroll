# Choose which models appear in the desktop picker

Open the **model selector** in an idle private chat. Choose **Favorites** for the saved list or **Load models** to request the current provider's catalog. From `/model`, open **Favorites** and use **Load models** there. The picker never refreshes the catalog in the background.

![Showing hidden IDs from a test catalog, with starred entries first](images/visibility-catalog.png)

## Find or hide a model

The default list includes the first 50 usable IDs in the desktop catalog's alphabetical order, your manual entries, the ID in the model field and the profile default. [Favorites](FavoriteModels.md) appear first. The current model and stars stay reachable even when hidden. The list shows each exact ID once. Speed and context variants with different IDs stay separate.

- Use the eye beside an ID to hide or restore it. From the filter, use **↑** and **↓** to select a row and **Alt+H** to change its visibility. **Shift+Enter** toggles the star independently.
- **Show hidden** temporarily includes hidden rows. Typing in **Filter models** also searches hidden IDs. Search ignores case. **Favorites only** limits both views to stars.
- **Edit** offers **Show all models**, **Hide all models** and **Reset visibility**. Show all restores previously seen IDs even if you make the change offline. The IDs appear the next time you load their catalog. Reset asks for confirmation, restores the default filter and keeps manual IDs and stars. Hiding every model also hides future arrivals until you restore a model or reset. Otherwise new IDs follow the default cutoff. Reordering the list does not undo a saved choice.

Visibility edits save immediately, even when you cancel the picker. They leave the chat, draft, default model, destination, speed and reasoning approvals unchanged. They do not contact providers.

## Keep or forget a manual ID

Typing in **Model ID** or **Filter models** does not create a saved entry. To keep an ID independently of the catalog, open **Favorites**, clear **Favorites only**, type its full spelling in the filter and choose **Add ID**. This option appears only when the search has no matches, including hidden models. The manual ID is available offline when you return to this profile and provider.

Choose **×** beside a manual model to forget its saved ID. If hidden, find it with search or **Show hidden** first. A model can still appear because it is starred, is the current selection, or appears in the provider's catalog. Remove its star separately if desired. Neither forgetting nor hiding switches the active model.

To actually use a model, select it and press **Enter** or choose **Review for this chat**. In `/model`, **Select** fills the form and **Review** opens the confirmation. Check the exact destination, model ID and possible charges. The [existing model review](ModelOptions.md) still applies to hidden and manually entered IDs. Availability and pricing are determined by the provider.

## Scope and limits

The filter is specific to one local profile and one saved provider route, including the protocol, full base URL and key variable name. It is unavailable for temporary overrides, managed GGUF servers, shared owners and API-managed chats. Initial setup, provider settings and the default-model chooser use their own lists. If another window changes the route or the visibility file, close and reopen the picker before making another edit.

The profile keeps a private `model-visibility-<fingerprint>.json` file per edited route. It stores fingerprints for visibility choices. Only explicit **Add ID** entries store readable IDs here. The file holds up to 256 manual IDs and 32,768 visibility choices. A catalog can contain up to 16,384 IDs. Reset the filter if old decisions fill the list. Use non-sensitive model IDs. The picker rejects recognizable credentials and known profile secrets. A damaged list leaves ordinary manual model entry available.

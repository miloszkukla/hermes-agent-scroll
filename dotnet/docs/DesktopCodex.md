# Codex on the desktop

Start a fresh text chat with a separate [Codex account](CodexAccount.md) in the current Hermes profile. Your usual provider, model, projects and other drafts stay in place. You can start without configuring a default provider.

## Before you start

The isolated app-server requires Linux x64 or arm64, a non-root account, trusted system bubblewrap at `/usr/bin/bwrap` and support for its sandbox. Select an absolute path to a trusted static Codex binary for your architecture, up to 512 MiB. A shell alias, wrapper script or installer won’t work. Hermes won’t download a binary or fall back to running outside the sandbox.

Every approved launch can use the network, including local services, and access this profile’s isolated Codex account. Verify the operation, profile, executable path, SHA-256 and private state directory in **Review Codex access**. Compare the digest against a trusted copy. Decline if you can’t establish trust.

![Desktop setup with an explicit executable and a separate model ID](images/codex-setup-compact.png)

## Open and sign in

1. In an idle private chat, type `/codex` on its own or use **Ctrl+K → Codex account and chat**. The same action appears in **Settings → Model** and **Set up a model**. Finish or disconnect any live viewer first.
2. Enter **Codex executable** or choose **Browse**. Use **Check status** for a reviewed signed-in or signed-out result. This checks only the selected profile.
3. Choose **Sign in** and approve its separate launch. Open the displayed verification address yourself in a trusted browser and enter only the code from your own current window. Never paste the code into chat. Hermes does not open the browser. The challenge clears on completion, failure or cancellation.
4. To remove the profile’s sign-in, end its active Codex thread, then choose **Sign out** and review the operation. Closing a chat alone keeps you signed in.

The executable path and model entry are temporary. Signing in does not start a chat. **Check status** and **Sign out** remain available while new work is paused.

![Review the binary and the operation before allowing it to start](images/codex-review.png)

## Start and return

Enter the **Model ID** supported by your account. Choose **Start Codex chat** and verify the model in the new launch review. Your account limits and any associated charges apply. The new tab starts empty. Send direct text up to 128 KiB per message. Codex maintains its own thread. Hermes saves the local transcript and records usage when reported.

Files, workspace references, tools, live input, queueing, steering and other provider modes are unavailable here. A slash command is never sent as a prompt. Use another tab for ordinary Hermes work. The **CODEX ON** indicator returns to the running thread. Only one owner can use the profile at a time, including between replies.

**End Codex chat** and closing its tab ask for confirmation. Resolve any draft conflict first. Stopping a reply, losing the process or closing Hermes also retires the thread. After an interruption check the saved conversation for an unanswered message. Hermes never automatically repeats a turn or switches providers. Reopening a transcript does not reconnect the Codex thread. To continue that saved history with your usual provider, review the destination first. To stay with Codex, start a fresh chat.

![A fresh text conversation with the Codex thread controls](images/codex-chat.png)

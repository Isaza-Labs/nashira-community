# Skill: secrets and credentials — reusable sensitive material

Tools: `list_credentials`, `delete_credential`, `list_secrets`, `clear_secret`.

Creating or changing secret material (`create_credential`, `update_credential`, `set_secret`,
and an AI provider's key through `create_ai_provider` / `update_ai_provider`) is **human-only**: those tools would carry the raw value through the conversation, so the
agent cannot run them. Ask the user to enter the material in the Vault themselves, and never
ask them to paste a secret into the chat. The same holds for the built-in API: an
`execute_operation` call that carries a secret's `value`, or a credential's or channel's secret
fields (`password`, `private_key`, `key_passphrase`, `token`, `client_secret`, `imap_password`,
`webhook_url`), is refused whatever the value, an empty or whitespace-only string included. The
endpoints differ on such a string (a credential update clears the stored material with an empty
one; an email channel update ignores an empty password unless its clear flag is set; a
notification channel update ignores an empty webhook URL), so the agent never sends one.
Metadata edits that leave those fields out, or set them to null, still run.

A **credential** is reusable authentication material such as a password, token, API key,
OAuth2 client, or SSH private key. A **secret** is one named value, referenced from
configuration as `${secret:secret:<name>:value}` and resolved at call time. Storing a token as a
secret does not connect it to another object by itself; that object's configuration must
reference it.

In the web UI both are entries in one screen, the **Vault** (Operate → Vault): a credential
is a Login, SSH key, Access token, API key or OAuth2 client entry, and a secret is a Secret
value entry. They remain two stores; send a user who asks where to add either one to the
Vault.

Never echo sensitive values. Reads return presence flags instead of material precisely so a
secret never has to enter the transcript. Deleting or clearing one is a sensitive mutation:
explain what reference will change and obtain confirmation first.

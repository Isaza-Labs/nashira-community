using System.Collections.Frozen;

namespace nashira_backend.Services.Ai.Tools;

/// <summary>
/// Which built-in tools hand the model text from outside the platform: a file, a document, an email, a repository,
/// a device, an MCP server, an HTTP API or a spec, or what a run or record kept of them. Their results are untrusted
/// data, fenced for the model and not repeated in the replayed history, whatever the Integrations:Hub setting is.
/// A hub connection's result is untrusted on the hub path (the gate screens it first); this is the rest.
/// <para>
/// Fails closed: a tool on neither list is treated as carrying outside content. Only a result that is purely the
/// platform's own (an identity, a permission list, a mutation's status, a skill the model is meant to follow) is
/// trusted. A test keeps every registered tool on exactly one list.
/// </para>
/// </summary>
public static class ToolResultTrust
{
    /// <summary>Tools whose results carry outside content.</summary>
    public static readonly FrozenSet<string> OutsideContent = new[]
    {
        // Files the user attached (their content is whatever the file holds).
        "parse_file",
        // Knowledge-base articles: imported or written from outside material.
        "search_knowledge", "get_knowledge_article",
        // Mailbox reads: messages and folder names from a mail server, written by anyone who can send mail. The
        // mailbox actions too: they answer with the server's folder names and error text.
        "list_email_folders", "list_emails", "read_email",
        "send_email", "mark_email", "move_email", "archive_email", "delete_email",
        // Repository content and git or GitHub output (file text, diffs, branch names, commit and remote messages).
        "git_list_files", "git_read_file", "git_diff", "git_pull", "git_status", "git_list_branches", "git_checkout",
        "git_write_file", "git_commit_push", "github_create_repo", "github_create_pr", "github_merge_pr",
        "git_list_webhooks",
        // Device output and inventory read from devices or an inventory source.
        "device_connect", "device_ping", "query_devices", "sync_netbox_inventory",
        // MCP servers: tool output and the tool descriptions the server publishes.
        "mcp_call", "list_mcp_tools",
        // HTTP APIs, their imported specs, and integration operation lists.
        "execute_operation", "discover_operations", "operation_detail", "list_apis", "get_spec", "list_integrations",
        // Reports and documents produced from earlier results.
        "read_report", "list_reports",
        // Workflow runs: step outputs from devices and APIs.
        "run_workflow",
        // Audit detail keeps the before/after state of what changed, outside text included.
        "get_audit_event",
        // Discovered learnings are built from tool error text.
        "list_learnings",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Tools whose results are the platform's own: status, identity, configuration, instructions.</summary>
    public static readonly FrozenSet<string> PlatformOwn = new[]
    {
        "whoami", "list_users", "create_user", "update_user", "delete_user",
        "list_ai_providers", "create_ai_provider", "update_ai_provider", "delete_ai_provider",
        "list_profiles", "create_profile", "update_profile", "delete_profile", "assign_profile",
        // Skills are instructions the model is meant to follow; fencing them would tell it not to.
        "list_skills", "get_skill", "load_skill", "create_skill", "update_skill", "delete_skill",
        "list_specs", "create_spec", "update_spec", "delete_spec",
        "create_learning", "update_learning", "delete_learning",
        "validate_template", "list_validations",
        "list_workflows", "get_workflow", "create_workflow", "update_workflow", "delete_workflow", "bulk_delete_workflows",
        "simulate_workflow", "promote_workflow",
        "list_snippets", "create_snippet", "bulk_delete_snippets",
        "create_device", "update_device", "delete_device", "bulk_delete_devices",
        "list_inventory_sources", "create_inventory_source", "update_inventory_source", "delete_inventory_source",
        "list_secrets", "set_secret", "clear_secret",
        "list_credentials", "create_credential", "update_credential", "delete_credential",
        "git_list_repositories", "git_create_webhook",
        "create_knowledge_article", "update_knowledge_article", "delete_knowledge_article",
        "export_table", "export_document", "save_report", "bulk_delete_reports",
        "list_audit_events", "verify_audit",
        "list_permission_domains", "get_user_permissions", "set_user_permissions",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a built-in tool's result is fenced as untrusted data: every tool not known to be the platform's own.</summary>
    public static bool CarriesOutsideContent(string toolName) => !PlatformOwn.Contains(toolName);
}

// Exact-call approvals (`/api/approvals`). A call on a hub connection that needs
// approval is approved as that one call: the requester decides it here, then the
// chat turn is sent again with the id in `approval_ids`. Approving never covers
// another call, another argument set or the rest of the conversation.

import { api } from '$lib/api/client';

export type ApprovalDecision = 'approve' | 'deny';

export interface DecidedApproval {
	approval_id: string;
	status: string;
	expires_at: string;
}

// `confirmText` is the tool name typed by the user; the server requires it, exactly,
// to approve a destructive call.
export function decideApproval(
	approvalId: string,
	decision: ApprovalDecision,
	confirmText?: string
): Promise<DecidedApproval> {
	return api<DecidedApproval>(`/approvals/${encodeURIComponent(approvalId)}/decide`, {
		method: 'POST',
		body: JSON.stringify(
			confirmText === undefined ? { decision } : { decision, confirm_text: confirmText }
		)
	});
}

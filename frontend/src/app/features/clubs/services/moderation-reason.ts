import { HttpParams } from '@angular/common/http';

import { strictHttpParams } from '../../../core/api/http/strict-http-parameter-codec';

/**
 * Request options that send a moderator's reason as the `reason` query parameter, encoded so a
 * typed `+` is not read as a space by the server. No reason, no parameter: an author deleting
 * their own content sends none.
 */
export function moderationReasonOptions(reason?: string): { params?: HttpParams } {
  return reason ? { params: strictHttpParams({ reason }) } : {};
}

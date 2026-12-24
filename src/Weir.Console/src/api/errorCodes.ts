// Weir's own error codes (SPEC §5.1, plus upstream_client_error and client_disconnected), for the outcome filter of
// /admin/requests (SPEC §14.4). The gateway's Endpoints/ErrorCode is the source; the .NET test
// Console_error_code_list_matches_the_gateway fails when this list and ErrorCode.All differ.
export const errorCodes = [
  'invalid_request',
  'stream_not_supported',
  'invalid_api_key',
  'model_not_allowed',
  'model_not_found',
  'request_timeout',
  'payload_too_large',
  'rate_limited',
  'budget_exceeded',
  'internal_error',
  'upstream_unavailable',
  'upstream_invalid_response',
  'upstream_circuit_open',
  'server_overloaded',
  'service_unavailable',
  'upstream_client_error',
  'client_disconnected',
] as const;

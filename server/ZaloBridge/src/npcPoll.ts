export type NpcPollInput = {
  question: string;
  options: string[];
  allowMultiChoices: boolean;
};

export function normalizeNpcPoll(value: unknown): NpcPollInput | null {
  if (!value || typeof value !== "object" || Array.isArray(value)) return null;
  const body = value as Record<string, unknown>;
  if (typeof body.question !== "string" || !Array.isArray(body.options) ||
      typeof body.allowMultiChoices !== "boolean") return null;
  const question = body.question.normalize("NFC").trim();
  if (!question || question.length > 200 || /[\u0000-\u001f\u007f]/u.test(question) ||
      body.options.length < 2 || body.options.length > 10 ||
      body.options.some(x => typeof x !== "string")) return null;
  const options = (body.options as string[]).map(x => x.normalize("NFC").trim());
  if (options.some(x => !x || x.length > 100 || /[\u0000-\u001f\u007f]/u.test(x)) ||
      new Set(options.map(x => x.toLowerCase())).size !== options.length) return null;
  return { question, options, allowMultiChoices: body.allowMultiChoices };
}

export async function createNpcPollWithApi(
  api: { createPoll(options: NpcPollInput & { expiredTime: number; allowAddNewOption: boolean; hideVotePreview: boolean; isAnonymous: boolean }, groupId: string): Promise<{poll_id?: unknown}> },
  groupId: string, poll: NpcPollInput,
) {
  const result = await api.createPoll({
    ...poll, expiredTime: 0, allowAddNewOption: false, hideVotePreview: false, isAnonymous: false,
  }, groupId);
  const raw = result?.poll_id;
  const pollId = typeof raw === "number" && Number.isSafeInteger(raw) || typeof raw === "string" ? String(raw) : "";
  if (!/^[1-9]\d{0,30}$/.test(pollId)) throw new Error("Native poll receipt missing");
  return { created: true, mock: false, pollId };
}

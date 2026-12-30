import { createClient } from "redis";

export const redis = createClient({ url: process.env.REDIS_URL });
export const TTL_SECONDS = 300;

export async function cached<T>(key: string, load: () => Promise<T>): Promise<T> {
  const hit = await redis.get(key);
  if (hit) return JSON.parse(hit) as T;
  const value = await load();
  await redis.set(key, JSON.stringify(value), { EX: TTL_SECONDS });
  return value;
}

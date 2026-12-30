import { cached } from "./cache";
import { repo } from "./repo";

export function getProduct(id: string) {
  return cached(`product:${id}`, () => repo.find(id));
}

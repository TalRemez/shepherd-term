import { PriceTag } from "./PriceTag";

export function ProductCard({ name, price }: { name: string; price: number }) {
  return <article><h3>{name}</h3><PriceTag amount={price} /></article>;
}

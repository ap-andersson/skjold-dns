import { useSearchParams } from "react-router";
import { useInstances } from "@/api/hooks";

/**
 * Which instance a page shows: this one (the default), another one by id, or all of them. Kept in the URL
 * (?instance=), so a link or a reload shows the same.
 */
export function useInstanceChoice() {
  const [params, setParams] = useSearchParams();
  const { data: instances } = useInstances();
  const others = instances?.members ?? [];
  const requested = params.get("instance") ?? "self";
  const instance = requested === "all" || others.some((m) => m.instanceId === requested) ? requested : "self";
  const setInstance = (value: string) =>
    setParams(
      (p) => {
        if (value === "self") p.delete("instance");
        else p.set("instance", value);
        return p;
      },
      { replace: true },
    );
  return { instance, setInstance, instances, others };
}

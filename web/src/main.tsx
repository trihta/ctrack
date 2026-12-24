import "@fontsource/inter/400.css";
import "@fontsource/inter/500.css";
import "@fontsource/inter/600.css";
import "@fontsource/space-grotesk/500.css";
import "@fontsource/space-grotesk/600.css";
import "./styles.css";
import { MutationCache, QueryCache, QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { BrowserRouter } from "react-router";
import { ApiError } from "./api";
import { App } from "./App";
import { Boundary } from "./Boundary";
import { keepJoinSecret } from "./join";
import { registerWorker } from "./shared";

keepJoinSecret();
registerWorker();

// Signed out in the middle of something: ask who is there, so that the app says it (App.tsx).
const signedOut = (e: unknown) => { if (e instanceof ApiError && e.status === 401) void queryClient.invalidateQueries({ queryKey: ["me"] }); };

const queryClient: QueryClient = new QueryClient({
  mutationCache: new MutationCache({ onError: signedOut }),
  queryCache: new QueryCache({ onError: (e, q) => { if (q.queryKey[0] !== "me") signedOut(e); } }),
  defaultOptions: {
    queries: {
      staleTime: 15_000,
      retry: (count, error) => !(error instanceof ApiError && error.status < 500) && count < 2,
    },
  },
});

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <QueryClientProvider client={queryClient}>
      <BrowserRouter>
        <Boundary><App /></Boundary>
      </BrowserRouter>
    </QueryClientProvider>
  </StrictMode>,
);

import { BrowserRouter, Navigate, Route, Routes } from "react-router-dom";
import { AppHome } from "./pages/AppHome";
import { SplashScreen } from "./pages/SplashScreen";
import { AppearanceProvider } from "./components/Appearance";

function App() {
  return (
    <AppearanceProvider>
      <BrowserRouter>
        <Routes>
          <Route path="/" element={<SplashScreen />} />
          <Route path="/app" element={<AppHome />} />
          <Route path="*" element={<Navigate to="/" replace />} />
        </Routes>
      </BrowserRouter>
    </AppearanceProvider>
  );
}

export default App;

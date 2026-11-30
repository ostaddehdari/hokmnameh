# اجرای ورود تلفنی آزمایشی در Unity Editor

این مسیر **فقط روی رایانهٔ توسعه** کار می‌کند. کد 12345 مالکیت شماره را ثابت نمی‌کند و هیچ پیامکی ارسال نمی‌شود. از شمارهٔ آزمایشی استفاده کنید؛ شماره به‌عنوان شناسه و نام نمایشی نمونه در PostgreSQL محلی ذخیره می‌شود. API عمومی `srun.ir` این مسیر را ندارد.

## آماده‌سازی API محلی

در WSL/Ubuntu با Docker، .NET 10 SDK و Unity 6000.3.0f1:

1. از ریشهٔ مخزن، `.env.example` را به `.env` کپی کنید و برای `POSTGRES_PASSWORD` و `HOKM_AUDIT_KEY_BASE64` مقادیر تصادفی معتبر بگذارید. فایل `.env` را منتشر نکنید.
2. در همان shell، `COMPOSE_FILE=docker-compose.yml:deploy/dev-phone-compose.yml` را export کنید. سپس `docker compose up -d postgres` و `./deploy/scripts/migrate.sh` را اجرا کنید. override فقط PostgreSQL را روی `127.0.0.1:15432` در دسترس API محلی می‌گذارد؛ کانتینر production API را با Development جایگزین نمی‌کند.
3. `ASPNETCORE_ENVIRONMENT=Development`، `Hokm__EnableFakePhoneLogin=true` و `ASPNETCORE_URLS=http://127.0.0.1:5081` را export کنید. `ConnectionStrings__Postgres` را با Host=127.0.0.1، Port=15432، نام DB/کاربر/رمز همان `.env` و `Hokm__AuditKeyBase64` را با مقدار کلید همان فایل تنظیم کنید؛ رمز و کلید را در لاگ یا چت نفرستید. سپس `dotnet run --project backend/src/Hokmnameh.Api/Hokmnameh.Api.csproj --no-launch-profile` را اجرا کنید. پاسخ `/hokmnameh/health/ready` باید 200 باشد.

## آزمون در Unity

1. پوشهٔ `unity/` را در Unity Hub باز کنید؛ از **Hokmnameh → Play Prototype in Unity** وارد Play Mode شوید.
2. API URL را روی `http://127.0.0.1:5081/hokmnameh` بگذارید و **Dev phone login (local API only)** را بزنید. یک شمارهٔ آزمایشی E.164 یا `09...` وارد و **Request demo code** را بزنید.
3. کد `12345` را وارد و **Verify demo code** را بزنید. نام نمایشی شماره و پروفایل باید برگردد. سپس تمرین با بات را شروع کنید. بار دوم با همان شماره باید همان `accountId` را برگرداند.
4. کد نادرست، همان challenge مصرف‌شده، و قطع/وصل اتصال را امتحان کنید. خروجی Console و تصویر Game View را بدون token و شمارهٔ واقعی بفرستید.
5. از منوی **Hokmnameh → Capture Game View evidence** در Play Mode تصویر بگیرید؛ خروجی در `unity/Library/HokmnamehQA/` فقط روی رایانهٔ شما ذخیره می‌شود. PASS/FAIL هر سناریو را پس از بازبینی خود تصویر ثبت کنید.

این بسته APK نیست. ورود تلفنی Production و ارسال واقعی پیامک تا انتخاب سرویس‌دهنده و آزمون امنیتی جداگانه فعال نخواهد شد.

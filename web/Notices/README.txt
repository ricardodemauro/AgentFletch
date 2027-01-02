AgentFletch framework-dependent web host
========================================

Keep this directory with the application. The files here apply to the
components identified below. They do not replace upstream terms.
See LICENSE-SCOPE.txt, LICENSE and Apache-2.0.txt for AgentFletch terms. The separately installed .NET and
ASP.NET Core shared frameworks are outside this distribution.

Browser
-------
3rdpartylicenses.txt is the Angular builder's report for the compiled
client. Keep it with the browser assets if copying them separately.

NuGet packages in the host dependency manifest
----------------------------------------------
The inventory includes packages that select dependencies without shipping
a DLL of their own. Versions, license expressions and copyright lines come
from the restored packages. Source links identify the license texts.

MIT (EFCore-MIT.txt)
© Microsoft Corporation. All rights reserved.
https://github.com/dotnet/dotnet/blob/70751fcf866e05a69b085a8d9e233b5da81aef80/src/efcore/LICENSE.txt

* Microsoft.Data.Sqlite.Core/10.0.16
* Microsoft.EntityFrameworkCore/10.0.16
* Microsoft.EntityFrameworkCore.Abstractions/10.0.16
* Microsoft.EntityFrameworkCore.Relational/10.0.16
* Microsoft.EntityFrameworkCore.Sqlite/10.0.16
* Microsoft.EntityFrameworkCore.Sqlite.Core/10.0.16

MIT (Extensions-MIT.txt and Extensions-Notices.txt)
© Microsoft Corporation. All rights reserved.
https://github.com/dotnet/extensions/tree/4ce23635cd1397ca82f7bc4e1acaa5eb4a79fb53
Files LICENSE and THIRD-PARTY-NOTICES.TXT

* Microsoft.Extensions.AI.Abstractions/10.11.1

MIT (Runtime-MIT.txt and THIRD-PARTY-NOTICES.TXT)
© Microsoft Corporation. All rights reserved.
https://github.com/dotnet/dotnet/tree/70751fcf866e05a69b085a8d9e233b5da81aef80/src/runtime
Files LICENSE.TXT and THIRD-PARTY-NOTICES.TXT. The latter is copied
directly from the DependencyModel package. These runtime texts also
cover the .NET 10.0.16 apphost template used by the SDK 10.0.405 build.

* Microsoft.Extensions.DependencyModel/10.0.16

Apache-2.0 (Apache-2.0.txt)
Copyright 2014-2024 SourceGear, LLC
https://github.com/ericsink/SQLitePCL.raw

* SQLitePCLRaw.bundle_e_sqlite3/2.1.14
* SQLitePCLRaw.core/2.1.14
* SQLitePCLRaw.lib.e_sqlite3/2.1.14
* SQLitePCLRaw.provider.e_sqlite3/2.1.14

The lib.e_sqlite3 package supplies the native SQLite builds under runtimes/.
The Apache-2.0 entry records the package declaration. SQLite itself is
described separately at https://sqlite.org/copyright.html.

Apache-2.0 (see ../TimerNotices for the timing adapter and dependency notices)
Copyright Marko Lahma
https://github.com/quartznet/quartznet/tree/v4.10.1

* Quartz/4.10.1

Apache-2.0 (Apache-2.0.txt and OpenTelemetry-Notices.txt)
Copyright The OpenTelemetry Authors
https://github.com/open-telemetry/opentelemetry-dotnet/tree/2563321301c8ddaed308a00add77ecfaaa341bf5

* OpenTelemetry/1.22.0
* OpenTelemetry.Api/1.22.0
* OpenTelemetry.Api.ProviderBuilderExtensions/1.22.0

MIT (Runtime-MIT.txt and DiagnosticSource-Notices.txt)
© Microsoft Corporation. All rights reserved.
https://github.com/dotnet/dotnet/tree/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f

* System.Diagnostics.DiagnosticSource/11.0.0

Tailwind CSS 4.3.5 (compiled styles)

MIT License

Copyright (c) Tailwind Labs, Inc.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

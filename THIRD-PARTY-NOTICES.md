# Third-Party Notices

DockDockle には、次の第三者のソフトウェア・成果物を利用、または参考にした部分があります。
これらには、DockDockle 本体のライセンス(`LICENSE`: PolyForm Noncommercial License 1.0.0)ではなく、それぞれ下記のライセンスが適用されます。

---

## 1. Windhawk「MacOS Minimize Animation」Mod

- 作者: Abdullah Masood (https://github.com/Abdullah-Masood-05)
- Mod ID: `macos-minimize-animation`(参考にしたバージョン: 3.3.0)
- ライセンス: MIT(Mod のソース冒頭に `@license MIT` と記載)
- 著作権表記について: Mod のソースには著作権の行がなく、作者名(`@author`)とライセンス(`@license MIT`)だけが書かれています。そのため、下の MIT ライセンスの著作権者は、作者名に基づいて記載しています。
- 利用箇所: `GenieLamp.cs` — macOS の「ランプ」型ジニーエフェクトの頂点の計算式(曲線)を、このソースの計算式を参考に C# で書き直したもの。
  `GenieD3D.cs` の、この曲線を使ったメッシュ変形もこれに基づく。

```
MIT License

Copyright (c) Abdullah Masood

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
```

## 2. Vortice.Windows(`Vortice.Direct3D11` ほか)

- NuGet パッケージ: `Vortice.Direct3D11` 3.x(Direct3D 11 / DXGI / DirectComposition の .NET バインディング)
- 公式: https://github.com/amerkoleci/Vortice.Windows
- ライセンス: MIT(著作権者: Amer Koleci and contributors)
- 利用箇所: `GenieD3D.cs`(Direct3D 版のジニーエフェクト)。Vortice を使わない WPF 描画版だけでビルドすることもできます(`DockDockle.csproj` の `UseD3DGenie`)。

```
The MIT License (MIT)

Copyright (c) Amer Koleci and Contributors

Permission is hereby granted, free of charge, to any person obtaining a
copy of this software and associated documentation files (the "Software"),
to deal in the Software without restriction, including without limitation
the rights to use, copy, modify, merge, publish, distribute, sublicense,
and/or sell copies of the Software, and to permit persons to whom the
Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in
all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL
THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
DEALINGS IN THE SOFTWARE.
```

## 3. .NET / WPF

- Microsoft .NET 10(WPF を含む)。MIT ライセンス。https://github.com/dotnet/runtime
- DockDockle は .NET のランタイムを同梱していません(別途インストールが必要です)。

---

## このリポジトリの原作部分

次は DockDockle 独自のコードです(上記の第三者のコードを含みません)。

- `Hook/DockDockleHook.c`、`Hook/DockDockleHookHost.c`(最小化の直前に通知するフック用の DLL とヘルパー)
- 上記以外のソースコード(`*.cs`、`*.xaml`)

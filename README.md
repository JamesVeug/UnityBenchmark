# Unity Benchmark Project

A Unity project made to benchmark various parts of Unity to see how they perform.


**Links**
- [Unity forum discussion](https://discussions.unity.com/t/coreclr-benchmarks/1731460)
- [Unity project on Github](https://github.com/JamesVeug/UnityBenchmark)


## Current Benchmarks
- [Loops (for vs foreach vs LinQ vs ZLinQ)](https://docs.google.com/spreadsheets/d/15QLOxsxJDlanQmaKZlu6uIqwhCrhbzRAee_n0WnDPDY/edit?usp=sharing)
- [GetComponent](https://docs.google.com/spreadsheets/d/1l0uR8oKgY7ItM3PRn8ryzxdRWZkrq5JzzHl2u0n5oqs/edit?usp=sharing)
- [GetTransform](https://docs.google.com/spreadsheets/d/1FyPaowpAp5YVHaeVYf7yTlie4917d2CiO1VvN4Q7bnY/edit?usp=sharing)
- [TransformMatrix](https://docs.google.com/spreadsheets/d/1gU3wMTpFMknTPcKKriNIOW-yjVSyh6wWOIaLAX-XSSw/edit?usp=sharing)
- [Reflection vs Direct reference](https://docs.google.com/spreadsheets/d/1vrqH1laWIPzX83oOCNihRIhccMcO6Jwie5JegP9QDVw/edit?usp=sharing)

## Supported Unity Versions
- 6000.7.0a2  (Mono, IL2CPP, CoreCLR)
- 6000.3.10f1  (Mono, IL2CPP)
- 2022.3.62f3  (Mono, IL2CPP)

## Supported Platforms
- Windows (Mono, IL2CPP, CoreCLR)
- Android (IL2CPP)

# How to setup

## Project
- Clone repository [Github](https://github.com/JamesVeug/UnityBenchmark)
- Install all Unity versions you will test with (Project uses `6000.7.0a2`)
  - See above for supported Unity versions
- Install modules for each Unity version you will test
  - IL2CPP, CoreCLR, Android


## Android

**Your PC**
- Setup ADB on your PC to make Android builds and connect to your device
  - Typing `adb devices` in command line should show your connected devices

**Your phone**
- Turn on Developer options
- Enable USB Debugging

# How does the benchmark work?

**Each benchmark is a .cs of its own that builds many `BenchmarkCase` of which are** 
- Executed `warmupIterations` times to ensure no JIT occur and reduces anomolys from happening 
- Executed `iterations` times to check for total allocations
- Executed 5x`iterations` times and returns which one took the least amount of time of the 5


**What does running `runbenchmark` do**?
1. Delete existing .csv files from `%appdata%\..\LocalLow\DefaultCompany\UnityBenchmark`
2. Copy project to a temporary folder
2. Execute Unity to make a build using the targeted Unity version/Backend/Platform
3. Run the build (Start benchmark)
4. Repeat until all are done


# How to run
> Note: Running benchmarks in editor will NOT produce accurate results. Allocations and warmups are disabled to assist testing .csv layouts 

- Open `run_benchmark_matrix.ps1` in a text editor
  - Look for `$Versions =` and modify which Unity versions you want to benchmark
  - Look for `$Backends =` and modify which Backends you want to benchmark
  - Look for `$Platforms =` and modify which Platforms you want to benchmark
  - Save
- Plug in your Android to your pc if you are running Android benchmarks
  - Close all open apps from your phone to free up as much memory as you can
- Close Unity and all applications
- Execute `runbenchmark.bat` for windows or `run_benchmark_matrix.ps1` for other
- Wait for the benchmark to finish (You may need to babysit your devices to ensure none of them go to sleep)
  - Depending on the tests and your devices this may take up to 1 hour
- A folder will open with all benchmarks in `.csv` form separated by test_platform_unityversion_backend
  - `%appdata%\..\LocalLow\DefaultCompany\UnityBenchmark`
- Execute `combinebenchmarks.bat` or `combine_benchmark_csvs.ps1` to join all of the same test into 1 .csv
  - `%appdata%\..\LocalLow\DefaultCompany\UnityBenchmark/combined` <--- Your benchmark results
- Done

# How to get `.csv` files from Android

> Note: When running `runbenchmark` the results will automatically be copied to your local computer. 

Run `extractfromandroid.bat` or `extractfromandroid.ps1` for other
















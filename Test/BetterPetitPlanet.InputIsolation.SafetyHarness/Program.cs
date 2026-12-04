int prior = await HarnessTests.Run();
int stage2 = await Stage2Scenarios.Run();
return prior == 0 && stage2 == 0 ? 0 : 1;

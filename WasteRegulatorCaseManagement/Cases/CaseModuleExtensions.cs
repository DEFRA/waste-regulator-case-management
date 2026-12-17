namespace WasteRegulatorCaseManagement.Cases;

public static class CaseModuleExtensions
{
	public static IServiceCollection AddCaseFramework(this IServiceCollection services)
	{
		services.AddSingleton(new CaseRegistry([]));
		services.AddSingleton<ICaseModuleConfigStore, CaseModuleConfigPersistence>();
		services.AddHostedService<CaseModuleConfigLoader>();
		services.AddHostedService<CaseSortKeyBackfill>();
		services.AddSingleton<ICaseService, CaseService>();
		return services;
	}
}

package com.microsoft.aspire.samples.petclinic;

import static java.util.stream.Collectors.toMap;
import static org.assertj.core.api.Assertions.assertThat;
import static org.hamcrest.Matchers.empty;
import static org.hamcrest.Matchers.greaterThan;
import static org.hamcrest.Matchers.greaterThanOrEqualTo;
import static org.hamcrest.Matchers.not;
import static org.mockito.ArgumentMatchers.any;
import static org.mockito.ArgumentMatchers.anyLong;
import static org.mockito.Mockito.doAnswer;
import static org.springframework.test.web.servlet.request.MockMvcRequestBuilders.get;
import static org.springframework.test.web.servlet.request.MockMvcRequestBuilders.post;
import static org.springframework.test.web.servlet.result.MockMvcResultMatchers.content;
import static org.springframework.test.web.servlet.result.MockMvcResultMatchers.jsonPath;
import static org.springframework.test.web.servlet.result.MockMvcResultMatchers.status;

import java.time.LocalDate;
import java.util.Map;
import java.util.concurrent.atomic.AtomicInteger;

import io.opentelemetry.sdk.OpenTelemetrySdk;
import io.opentelemetry.sdk.metrics.SdkMeterProvider;
import io.opentelemetry.sdk.metrics.data.LongPointData;
import io.opentelemetry.sdk.testing.exporter.InMemoryMetricReader;

import org.junit.jupiter.api.Test;
import org.springframework.beans.factory.annotation.Autowired;
import org.springframework.boot.test.context.SpringBootTest;
import org.springframework.boot.webmvc.test.autoconfigure.AutoConfigureMockMvc;
import org.springframework.test.context.ActiveProfiles;
import org.springframework.test.context.bean.override.convention.TestBean;
import org.springframework.test.context.bean.override.mockito.MockitoSpyBean;
import org.springframework.test.web.servlet.MockMvc;

import com.microsoft.aspire.samples.petclinic.VisitRepository.SpecialtyCount;

@SpringBootTest(properties = {
	"petclinic.demo.enabled=true",
	"spring.datasource.url=jdbc:h2:mem:petclinic-demo"
})
@AutoConfigureMockMvc
@ActiveProfiles("test")
class DemoEndpointsTests {
	private static final InMemoryMetricReader metrics = InMemoryMetricReader.create();

	@Autowired
	private MockMvc mvc;

	@Autowired
	private VisitRepository visits;

	@MockitoSpyBean
	private VisitScheduler scheduler;

	@TestBean
	private ClinicTelemetry telemetry;

	static ClinicTelemetry telemetry() {
		var meterProvider = SdkMeterProvider.builder().registerMetricReader(metrics).build();
		return new ClinicTelemetry(OpenTelemetrySdk.builder().setMeterProvider(meterProvider).build());
	}

	@Test
	void simulatedTrafficBooksVisitsAndHitsTheExpectedProblems() throws Exception {
		mvc.perform(post("/demo/simulate"))
			.andExpect(status().isOk())
			.andExpect(jsonPath("$.visitsBooked", greaterThan(0)))
			.andExpect(jsonPath("$.slotConflicts", greaterThanOrEqualTo(1)))
			.andExpect(jsonPath("$.invalidRequests").value(1));
		// The simulated bookings and cancellation update the scheduled-visits metric as they commit.
		assertThat(scheduledVisitsMetric()).isEqualTo(scheduledVisitsInDatabase());

		mvc.perform(post("/demo/seed"))
			.andExpect(status().isOk())
			.andExpect(jsonPath("$.booked", greaterThanOrEqualTo(21)));
		assertThat(scheduledVisitsMetric()).isEqualTo(scheduledVisitsInDatabase());
	}

	@Test
	void aSeedThatFailsPartwayKeepsTheCurrentSchedule() throws Exception {
		var schedule = get("/api/visits").param("from", LocalDate.now().toString()).param("days", "5");
		var before = mvc.perform(schedule)
			.andExpect(jsonPath("$", not(empty())))
			.andReturn().getResponse().getContentAsString();
		var metricBefore = scheduledVisitsMetric();
		assertThat(metricBefore).isNotEmpty().isEqualTo(scheduledVisitsInDatabase());

		var bookings = new AtomicInteger();
		doAnswer(invocation -> {
			if (bookings.incrementAndGet() == 5) {
				throw new IllegalStateException("Simulated database failure");
			}
			return invocation.callRealMethod();
		}).when(scheduler).book(anyLong(), anyLong(), any());

		mvc.perform(post("/demo/seed"))
			.andExpect(status().isInternalServerError());

		mvc.perform(schedule)
			.andExpect(content().string(before));
		assertThat(scheduledVisitsMetric()).isEqualTo(metricBefore);
	}

	/** The petclinic.visits.scheduled values by vet specialty, leaving out specialties at zero. */
	private static Map<String, Long> scheduledVisitsMetric() {
		return metrics.collectAllMetrics().stream()
			.filter(metric -> metric.getName().equals("petclinic.visits.scheduled"))
			.flatMap(metric -> metric.getLongSumData().getPoints().stream())
			.filter(point -> point.getValue() != 0)
			.collect(toMap(point -> point.getAttributes().get(ClinicTelemetry.VET_SPECIALTY), LongPointData::getValue));
	}

	private Map<String, Long> scheduledVisitsInDatabase() {
		return visits.countBySpecialty(VisitStatus.SCHEDULED).stream()
			.collect(toMap(SpecialtyCount::getSpecialty, SpecialtyCount::getVisits));
	}
}
